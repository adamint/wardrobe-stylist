using System.Text.RegularExpressions;

namespace Cloakroom;

// Shoes built for one activity: dance sneakers, running shoes, cleats, climbing shoes. Read from the name, category and
// notes, so it works before anyone tags them. Strict ones never go into an everyday look; the rest only stand in when
// nothing else fits. A person's own everyday tag ("casual" on their dance sneakers) lifts the reservation.
public static partial class Specialty
{
    // The activity occasions, by key. Matches Occasions.Activities in the styling engine.
    public static readonly string[] Activities = ["hiking", "running", "gym", "swim", "ski", "cycling", "yoga", "tennis", "climbing", "dance"];

    // What: the plain name ("dance shoes"). For: the occasions they're made for. AlsoFine: everyday occasions they suit too.
    public sealed record Use(string What, string[] For, bool Strict, string[] AlsoFine);

    private sealed record Rule(Regex Words, Use Use);

    private static Regex R(string pattern) => new($@"\b(?:{pattern})\b", RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    // First match wins, so the specific ones come first: "trail running shoes" are running shoes, not hiking shoes.
    private static readonly Rule[] Rules =
    [
        new(R(@"danc(?:e|es|ing)|ballet|ballroom|salsa|tango|bachata|pointe|(?:jazz|tap|latin|character) shoes?"), new("dance shoes", ["dance"], true, [])),
        new(R(@"climbing|bouldering|climber"), new("climbing shoes", ["climbing"], true, [])),
        new(R(@"cycling|bike shoes?|spd|clipless|clip-in"), new("cycling shoes", ["cycling"], true, [])),
        new(R(@"ski boots?|snowboard boots?"), new("ski boots", ["ski"], true, [])),
        new(R(@"water shoes?|aqua shoes?|swim shoes?|reef shoes?"), new("water shoes", ["swim"], true, [])),
        // Cleats and golf or bowling shoes have no occasion here, so they only come out when pinned.
        new(R(@"cleats?|football boots?|soccer|spikes|studded|golf|bowling"), new("sports shoes", [], true, [])),
        new(R(@"slippers?|house shoes?"), new("slippers", ["work-from-home"], true, [])),
        new(R(@"trail running|trail runners?|speedgoat|speedcross"), new("trail running shoes", ["running", "hiking"], false, ["outdoor", "travel"])),
        new(R(@"running|runners?|pegasus|vomero|invincible|clifton|bondi|ghost|gel-?\w+|kayano|nimbus|novablast|vaporfly|alphafly|endorphin|cloudmonster|cloudsurfer"),
            new("running shoes", ["running", "gym"], false, [])),
        new(R(@"cross ?trainers?|cross-trainers?|training shoes?|metcon|nano x?\d*|lifting shoes?|weightlifting"), new("training shoes", ["gym"], false, [])),
        new(R(@"tennis|pickleball|court shoes?"), new("court shoes", ["tennis"], false, ["casual", "errands"])),
        new(R(@"hiking|hikers?|trail shoes?|approach shoes?|trekking|x ultra"), new("hiking boots", ["hiking"], false, ["outdoor", "travel", "winter-day"])),
    ];

    public static Use? Of(Garment g)
    {
        if (Slots.ForCategory(g.Category) != "shoes") return null;
        // Notes stay out of it: "great for running errands" doesn't make a running shoe.
        var text = $"{g.Name} {g.Category}";
        var everyday = g.Occasions.Where(o => !Activities.Contains(o, StringComparer.OrdinalIgnoreCase)).ToList();
        var use = Rules.FirstOrDefault(r => r.Words.IsMatch(text))?.Use;
        // Plain "tennis shoes" is everyday American English for sneakers; only "court" or "pickleball" says court shoes.
        if (use is { What: "court shoes" } && !Regex.IsMatch($"{g.Name} {g.Category}", @"\b(court|pickleball)\b", RegexOptions.IgnoreCase)) use = null;
        var tagged = g.Occasions.Where(o => Activities.Contains(o, StringComparer.OrdinalIgnoreCase)).Select(o => o.ToLowerInvariant()).ToArray();
        // Tagged only for activities: kept for those, like a running shoe would be.
        if (use is null && tagged.Length > 0 && everyday.Count == 0) use = new("athletic shoes", tagged, false, []);
        if (use is null || everyday.Count > 0) return null;
        return tagged.Length == 0 ? use : use with { For = [.. use.For.Union(tagged)] };
    }

    // Whether the shoes are made for this occasion: dance sneakers for dancing, running shoes for a run.
    public static bool IsFor(Garment g, string occasion) => Of(g) is { } use && use.For.Contains(occasion);

    // Built for some activity other than this one: running shoes on a climbing day.
    public static bool IsForOther(Garment g, string occasion) => Of(g) is { } use && !use.For.Contains(occasion) && !use.AlsoFine.Contains(occasion);

    // Tags specialty shoes with their activity when they come in, so the occasion shows on the piece and can be changed.
    // Leaves alone anything someone already tagged.
    public static void Tag(Garment g, string source)
    {
        if (g.Occasions.Count > 0 || Of(g) is not { For.Length: > 0 } use) return;
        AutoLabels.Apply(g, "occasions", string.Join(",", use.For), source, 0.7);
    }
}
