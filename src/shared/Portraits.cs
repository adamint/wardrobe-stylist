using System.Text;
using System.Text.Json;

namespace Cloakroom;

// Photos of the person are tagged with the view they show. The full-length ones (front, three-quarter, side, back) are
// the base of a look board and likeness references for a try-on. The face close-up is a likeness reference and the
// photo color advice reads, never a picture of the whole person.
public static class PortraitViews
{
    public const string Front = "front";
    public const string ThreeQuarter = "three-quarter";
    public const string Side = "side";
    public const string Back = "back";
    public const string Face = "face";
    public const string Walking = "walking";

    public static readonly string[] Views = [Front, ThreeQuarter, Side, Back, Face];
    public static readonly string[] FullLength = [Front, ThreeQuarter, Side, Back];
    // A try-on is a new picture, so it can be seen from any of these, whatever photos were uploaded.
    public static readonly string[] Angles = [Front, ThreeQuarter, Side, Back, Walking];

    public const string ViewChoices = "front, three-quarter (45°), side, back or face";
    public const string AngleChoices = "front, three-quarter (45°), side, back or walking";

    // A portrait saved before views existed, or with a view this version doesn't know, reads as a front view.
    public static string Of(string? stored) => Normalize(stored) ?? Front;

    // The stored name for what the person or ChatGPT typed, or null when it's blank or not a view.
    public static string? Normalize(string? raw)
    {
        var key = (raw ?? "").Trim().ToLowerInvariant().Replace('_', ' ').Replace('-', ' ').Replace("°", "").Replace("degrees", "").Trim();
        return key switch
        {
            "front" or "front view" or "straight on" => Front,
            "three quarter" or "threequarter" or "3/4" or "45" or "quarter" or "angle" or "angled" => ThreeQuarter,
            "side" or "side view" or "profile" or "left" or "right" or "90" => Side,
            "back" or "back view" or "rear" or "behind" => Back,
            "face" or "close up" or "closeup" or "headshot" or "head" or "face close up" => Face,
            _ => null,
        };
    }

    public static string? NormalizeAngle(string? raw)
    {
        var key = (raw ?? "").Trim().ToLowerInvariant();
        if (key is "walking" or "walk" or "relaxed" or "mid-stride" or "stride") return Walking;
        return Normalize(raw) is { } view && view != Face ? view : null;
    }

    public static string Label(string view) => view switch
    {
        ThreeQuarter => "45°",
        Side => "side",
        Back => "back",
        Face => "face close-up",
        Walking => "walking",
        _ => "front",
    };

    public static IEnumerable<MediaAsset> Ordered(IEnumerable<MediaAsset> portraits) =>
        portraits.OrderBy(p => Array.IndexOf(Views, Of(p.View))).ThenByDescending(p => p.CreatedAt);

    // The full-length photo a look board shows, and the try-on's closest reference: the newest photo from that angle,
    // else front, 45°, side, back. Never the face close-up, which can't show the pieces on the person.
    public static MediaAsset? PickBase(IEnumerable<MediaAsset> portraits, string? angle)
    {
        var full = portraits.Where(p => Of(p.View) != Face).OrderByDescending(p => p.CreatedAt).ToList();
        return full.FirstOrDefault(p => Of(p.View) == angle)
            ?? FullLength.Select(v => full.FirstOrDefault(p => Of(p.View) == v)).FirstOrDefault(p => p is not null);
    }

    public const int MaxReferences = 4;

    // The photos of the person a try-on is drawn from, in the order they're sent: the face close-up first for identity,
    // then the photo from the requested angle, then one of each other full-length view. At most MaxReferences, so the
    // garments still fit in the image model's 16.
    public static List<MediaAsset> References(IEnumerable<MediaAsset> portraits, string angle)
    {
        var list = portraits.OrderByDescending(p => p.CreatedAt).ToList();
        var picked = new List<MediaAsset>();
        void Add(MediaAsset? p) { if (p is not null && !picked.Contains(p) && picked.Count < MaxReferences) picked.Add(p); }
        Add(list.FirstOrDefault(p => Of(p.View) == Face));
        Add(PickBase(list, angle));
        foreach (var view in FullLength) Add(list.FirstOrDefault(p => Of(p.View) == view));
        return picked;
    }
}

// The image service takes up to 16 input images per try-on, and up to MaxReferences of them are portraits.
public static class TryOnLimits
{
    public const int MaxPieces = 16 - PortraitViews.MaxReferences;
}

public sealed record TryOnReference(string View);
// Details are the piece's labels (kind, size, measurements, color, pattern, fabric, fit), so the cut and length are kept,
// not just the look. Measured says its own measurements are in the details.
public sealed record TryOnGarment(string Name, bool BackView, string? Details = null, bool Measured = false)
{
    // The size label comes along in the category's terms ("size 40R (chest 40 in, regular length)", "52-18-145 (...)"),
    // since some encode length, which the person's height and the garment's own measurements give scale to.
    public static string? DetailsOf(string? category, string? size, string? color, string? pattern, string? fabric, string? fit, string? fitNotes,
        IEnumerable<GarmentMeasurement>? measurements = null)
    {
        var parts = new[] { category, GarmentMeasures.For(category).SizePhrase(size), GarmentMeasures.Describe(category, measurements), color, pattern is null or "solid" ? null : pattern, fabric, fit is null ? null : $"{fit} fit", fitNotes }
            .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).ToList();
        return parts.Count == 0 ? null : string.Join("; ", parts);
    }
}

// The person's saved measurements as a try-on uses them: height and weight said plainly, the rest listed.
public sealed record TryOnBody(string? Height, string? Weight, string? Other)
{
    public static TryOnBody? From(IEnumerable<Measurement>? measurements)
    {
        var saved = (measurements ?? []).Where(m => !string.IsNullOrWhiteSpace(m.Name) && !string.IsNullOrWhiteSpace(m.Value)).ToList();
        string? Take(string name) => saved.LastOrDefault(m => m.Name.Trim().Equals(name, StringComparison.OrdinalIgnoreCase))?.Value.Trim();
        var rest = saved.Where(m => !m.Name.Trim().Equals("height", StringComparison.OrdinalIgnoreCase) && !m.Name.Trim().Equals("weight", StringComparison.OrdinalIgnoreCase))
            .Select(m => $"{m.Name.Trim()} {m.Value.Trim()}").ToList();
        var body = new TryOnBody(Take("height"), Take("weight"), rest.Count == 0 ? null : string.Join(", ", rest));
        return body is { Height: null, Weight: null, Other: null } ? null : body;
    }

    // Said right after the likeness rules, so the person is drawn at their real size and the garments fall where they would.
    public string? Size()
    {
        if (Height is { Length: > 0 } height)
            return $"They are {height} tall{(Weight is { Length: > 0 } w ? $", about {w}" : "")}. Draw them at that height and build, and let every garment fall " +
                "where it would on someone that size: hems, sleeve and trouser lengths included.";
        return Weight is { Length: > 0 } weight ? $"They weigh about {weight}. Draw them at that build." : null;
    }
}

public sealed record TryOnCheck(bool SamePerson, bool Build, bool SkinAndHair, bool Garments, int Score, string Problems)
{
    public bool Passed => SamePerson && Build && SkinAndHair && Garments && Score >= 8;

    public const string Prompt =
        "You check an AI try-on image for faithfulness. Image 1 is the generated image. The images after it are real reference photos of " +
        "the same person, then photos of the garments they should be wearing. Judge strictly. If the reference photos don't show a " +
        "real person, samePerson, build and skinAndHair are false. When the generated image shows the person " +
        "from behind, judge hair, skin tone and build, and count samePerson as true unless something visible contradicts it. " +
        "Answer only JSON: {\"samePerson\": true|false, \"build\": true|false, \"skinAndHair\": true|false, \"garments\": true|false, " +
        "\"score\": 0-10, \"problems\": \"what differs, in a few words, or empty\"}. samePerson: the face and features are recognizably the " +
        "person in the references: someone who knows them would recognize them at once; a lookalike or a generic, idealized version is false. " +
        "build: shoulder width, frame (slim or broad), neck, limb length, posture and proportions match the full-length photo: the head's size " +
        "relative to the body (about how many head-heights tall they are), torso-to-leg ratio and leg length. Taller-looking proportions, " +
        "longer legs, a smaller head, broader shoulders, added bulk or a more athletic body is false. skinAndHair: skin tone and hair color, length and texture match. " +
        "garments: check each garment against its photo and details one by one: color and shade, pattern and its scale, fabric texture, and " +
        "silhouette (where a coat or top ends, sleeve length, leg width and taper, rise, collar and lapels), plus visible details like buttons, " +
        "pockets and logos. Any garment that differs in one of these, is missing, or anything added that wasn't asked for, makes it false. " +
        "In problems, name each garment that's off and how, and anything off about the person.";

    // Null when the answer isn't the JSON asked for, so a garbled reply never counts as a pass.
    public static TryOnCheck? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            bool Flag(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
            var score = root.TryGetProperty("score", out var s) && s.TryGetDouble(out var n) ? (int)Math.Clamp(Math.Round(n), 0, 10) : 0;
            var problems = root.TryGetProperty("problems", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString()!.Trim() : "";
            return new TryOnCheck(Flag("samePerson"), Flag("build"), Flag("skinAndHair"), Flag("garments"), score, problems.Length > 200 ? problems[..200] : problems);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class TryOnPrompt
{
    private static string Phrase(string angle) => angle switch
    {
        PortraitViews.ThreeQuarter => "from a three-quarter angle, body turned about 45 degrees from the camera, standing relaxed",
        PortraitViews.Side => "from the side, in profile, standing relaxed",
        PortraitViews.Back => "from behind, showing their back and the back of each garment",
        PortraitViews.Walking => "from the front at a slight angle, mid-stride in a natural, relaxed walk",
        _ => "straight on from the front, standing relaxed with arms at their sides",
    };

    private static string Describe(string view) => view switch
    {
        PortraitViews.Face => "a close-up of their face; use it for facial features, skin tone, hair and eyes",
        PortraitViews.ThreeQuarter => "full length, from a 45-degree angle",
        PortraitViews.Side => "full length, from the side",
        PortraitViews.Back => "full length, from behind",
        _ => "full length, from the front",
    };

    // Images go in this order: the person's photos, then one photo per garment. The prompt names every image, so the
    // model never mistakes a reference's clothes or background for something to keep.
    public static string Build(string angle, IReadOnlyList<TryOnReference> people, IReadOnlyList<TryOnGarment> garments, string? fix = null, TryOnBody? body = null)
    {
        var text = new StringBuilder();
        var last = people.Count;
        text.Append($"Make a new, photorealistic full-length photo of the person in {Images(last)}, wearing the garments in ");
        text.Append(garments.Count == 1 ? $"image {last + 1}" : $"images {last + 1} to {last + garments.Count}");
        text.Append($", seen {Phrase(angle)}.\n\n");
        People(text, people);
        for (var i = 0; i < garments.Count; i++) text.Append($"Image {last + i + 1}: a garment to wear{Garment(garments[i], true)}.\n");
        return Rules(text, angle, fix, body, measured: garments.Any(g => g.Measured));
    }

    // Images go in this order: the person's photos, then one sheet with every garment on it (Imaging.GarmentSheet), for
    // image models that take only a few inputs. The garments are listed in the sheet's reading order. MAI-Image follows
    // the scene and pose only when they come first; told last, it copies the room and pose from the portraits.
    public static string BuildWithSheet(string angle, IReadOnlyList<TryOnReference> people, IReadOnlyList<TryOnGarment> garments, string? fix = null, TryOnBody? body = null)
    {
        var text = new StringBuilder();
        var sheet = people.Count + 1;
        text.Append("Studio photo on a plain, seamless light grey backdrop: not the room from the reference photos, no hallway, door, bicycle or furniture. " +
            $"Soft even light. {Stance(angle)}, the whole body from head to feet in frame.\n\n");
        text.Append($"Make a new, photorealistic full-length photo of the person in {Images(people.Count)}, wearing the garments laid out in the last image (image {sheet}).\n\n");
        People(text, people);
        text.Append($"Image {sheet}: a sheet of the garments to wear on a white background, left to right, top to bottom. Wear all of them; the sheet's white background and layout aren't part of the outfit.\n");
        for (var i = 0; i < garments.Count; i++)
        {
            var g = Garment(garments[i], false);
            text.Append($"{i + 1}. {(g.Length > 0 ? g : "A garment")}.\n");
        }
        return Rules(text, angle, fix, body, scene: false, measured: garments.Any(g => g.Measured));
    }

    private static string Stance(string angle) => angle switch
    {
        PortraitViews.ThreeQuarter => "The person stands with their body turned about 45 degrees from the camera, arms relaxed at their sides, hands visible",
        PortraitViews.Side => "The person stands side-on to the camera, in profile, arms relaxed at their sides",
        PortraitViews.Back => "The person stands with their back to the camera, arms relaxed at their sides, showing the back of each garment",
        PortraitViews.Walking => "The person walks toward the camera at a slight angle, mid-stride in a natural, relaxed walk, hands visible",
        _ => "The person stands facing the camera, arms relaxed at their sides, hands visible",
    };

    private static string Images(int count) => count == 1 ? "image 1" : $"images 1 to {count}";

    private static void People(StringBuilder text, IReadOnlyList<TryOnReference> people)
    {
        for (var i = 0; i < people.Count; i++) text.Append($"Image {i + 1}: the person, {Describe(people[i].View)}.\n");
    }

    private static string Garment(TryOnGarment g, bool lead)
    {
        var name = string.IsNullOrWhiteSpace(g.Name) ? "" : (lead ? ", " : "") + g.Name.Trim();
        var details = string.IsNullOrWhiteSpace(g.Details) ? "" : $"{(name.Length > 0 || lead ? " " : "")}({g.Details!.Trim()})";
        var back = g.BackView ? $"{(name.Length > 0 || details.Length > 0 || lead ? ", " : "")}photographed from the back" : "";
        return name + details + back;
    }

    private static string Rules(StringBuilder text, string angle, string? fix, TryOnBody? body, bool scene = true, bool measured = false)
    {
        if (!string.IsNullOrWhiteSpace(body?.Other)) text.Append($"The person's measurements: {body.Other.Trim()}.\n");
        text.Append("\nIn order of importance:\n");
        text.Append("1. Likeness above everything. It must be unmistakably the same person: the same face and features, hair color, length and texture, " +
            "skin tone, build, height and body proportions, and natural posture. Match their real frame and proportions from the full-length photos: the same " +
            "shoulder width, neck, chest and limb length, the same head size relative to the body, the same torso-to-leg ratio and leg length. " +
            "Don't make them taller, longer-legged or smaller-headed than they are (fashion-model proportions are wrong here), and keep any " +
            "wide-angle lens stretch in their photos out of it. Don't idealize, slim, bulk up, broaden the shoulders, age or restyle them, and don't add " +
            "bulk under outerwear beyond what the garment itself adds. Use their photos only for who they are; ignore the clothes, background and " +
            "framing in them.\n");
        if (body?.Size() is { } size) text.Append(size + "\n");
        text.Append("2. Every garment exactly as photographed, never a generic version of it: the same color and shade, pattern and its scale, " +
            "fabric texture, and silhouette: where a coat, jacket or top ends, sleeve length, leg width and taper (wide-leg stays wide-leg), " +
            "rise, collar and lapel shape, and visible details like buttons, pockets and logos. Wear every listed garment, accessories " +
            "included, and nothing else: don't add a belt, tie, bag or other piece that isn't listed, or logos or text. " +
            "Take each garment's length from its photo: where the hem sits relative to the cuffs of its sleeves is where it sits on the body.");
        if (measured) text.Append(" Where a garment lists its own measurements, use them with the person's height to place its hems and sleeve ends.");
        if (angle == PortraitViews.Back) text.Append(" Show the back of every garment; where a garment's photo shows only its front, keep its color and fabric for the back.");
        if (scene)
        {
            text.Append("\n3. A plain, light neutral-gray studio background with soft, even light. The whole body in frame, head to toe.\n");
            text.Append($"4. The angle: {Phrase(angle)}.");
        }
        if (!string.IsNullOrWhiteSpace(fix)) text.Append($"\n\nA previous attempt was off: {fix.Trim().TrimEnd('.')}. Correct that.");
        return text.ToString();
    }

    // Only some image models take input_fidelity. gpt-image-1 and gpt-image-1.5 take "high"; gpt-image-1-mini only
    // takes "low" (its default) and newer models refuse the parameter, so it's left off for them.
    public static string? Fidelity(string? model)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        if (m.Contains("mini")) return null;
        return m == "gpt-image-1" || m.StartsWith("gpt-image-1-") || m.StartsWith("gpt-image-1.") ? "high" : null;
    }
}
