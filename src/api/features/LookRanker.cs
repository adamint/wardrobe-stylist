using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

// Looks the rules built for one request, best first, and how many to show.
// Activity kits (ski, cycling) keep the rules' order: the right gear matters more there than how it looks.
public sealed record RankGroup(string Label, IReadOnlyList<Look> Candidates, int Count, bool Kit = false);

// An optional second opinion on the rule engine's looks. The rules build a dozen valid candidates; the household's
// model picks the best few and writes one specific reason for each. Anything off (no model, AI turned off, the
// monthly cap reached, a timeout, a key that wasn't offered) leaves the rule order as it was.
public sealed partial class LookRanker(CloakroomDb db, IConfiguration config, IHttpClientFactory http, AiBudget budget, ILogger<LookRanker> logger)
{
    public const int Candidates = 12;

    // The model only sees the rules' top picks, twice what it has to choose, so a weak look can't sneak in.
    private static IReadOnlyList<RankGroup> Shortlist(IReadOnlyList<RankGroup> groups) =>
        groups.Select(g => g with { Candidates = g.Candidates.Take(Math.Max(g.Count * 2, g.Count + 2)).ToList() }).ToList();

    public async Task<IReadOnlyList<IReadOnlyList<Look>>> RankAsync(IReadOnlyList<RankGroup> groups, IReadOnlyList<Garment> wardrobe, string? context)
    {
        groups = Shortlist(groups);
        var fallback = RuleOrder(groups);
        if (groups.All(g => g.Kit || g.Candidates.Count <= 1)) return fallback;
        var endpoint = config["Cloakroom:Ai:Endpoint"];
        var key = config["Cloakroom:Ai:Key"];
        var model = config["Cloakroom:Ai:Model"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model)) return fallback;
        var profile = await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync();
        if (profile?.AiOptOut == true) return fallback;
        if (!await budget.TryUseAsync(AiKind.Text)) return fallback;

        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            var client = http.CreateClient("weather");
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/chat/completions");
            request.Headers.Authorization = new("Bearer", key);
            request.Content = JsonContent.Create(new
            {
                model,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = System },
                    new { role = "user", content = Prompt(groups, wardrobe, context, profile) },
                },
            });
            using var response = await client.SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode) return fallback;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
            return Apply(groups, content) ?? fallback;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException or IndexOutOfRangeException)
        {
            logger.LogInformation(ex, "The look ranker didn't answer; keeping the rule order.");
            return fallback;
        }
    }

    private const string System =
        "You're a sharp personal stylist reviewing outfit candidates from someone's own wardrobe. " +
        "For each group, pick the best looks, as many as the group asks for, from its candidates only, by key. " +
        "Candidates are listed best first by a rules engine; keep that order unless you see a clear styling reason to change it. " +
        "Prefer looks a well-dressed person would actually wear: pieces of a similar formality and style, fabric weights that suit each other and the season, " +
        "shoes that fit the rest. Avoid sporty or lounge pieces with tailoring, boots or heavy winter fabrics with shorts, and trail gear in town. " +
        "Follow the usual menswear and womenswear standards: a neutral base with one accent color at most, one bold pattern at most, " +
        "the belt and any leather watch strap matching the shoes (brown with brown, black with black), linen and seersucker for summer and flannel, tweed and corduroy for winter, " +
        "dress shoes with a suit, and an overcoat rather than a sweater under a suit worn with a tie. Shoes climb from sneakers to boots, loafers, derbies and oxfords; " +
        "match them to the rest of the look rather than to the dressiest piece. " +
        "Pick looks that differ from each other in the bottom, dress, suit or shoes, not just a different shirt. For each pick write one reason, under 16 words, with one specific observation about why these pieces work together, " +
        "for example \"The flannel's weight suits rinse denim and the Iron Rangers.\" Refer to pieces the way a person would (the flannel, the boots), not by listing every color. " +
        "Pieces are listed from the inside out: a knit is worn over the shirt before it, a coat over everything. Only mention pieces in that look. " +
        "Write a complete, grammatical sentence in plain American English. " +
        "Say something concrete a person getting dressed would act on: why this shoe and not another, how the layers sit, which piece carries the color. " +
        "Don't restate the forecast or temperature, and don't call a piece \"suitable\" or say it \"suits\" the weather or offers protection. " +
        "Good: \"Brown boots and a brown belt tie the chinos to the camel coat.\" or \"A plain tee lets the Breton stripes do the talking.\" " +
        "Bad: \"The sweater suits the drizzle and 65°F temperature.\" Those examples show the tone; don't reuse their wording, and only describe what's really in the look. " +
        "Don't say pieces \"work well\", \"pair well\", \"complement\", \"soften\" or \"balance\" each other, or that they \"create\" a look; say what they do instead. " +
        "No filler words like \"elevated\", \"effortless\", \"cohesive\", \"versatile\", \"timeless\", \"harmony\", \"blend\", \"refined\" or \"season-appropriate\", no exclamation marks, and don't call the look perfect. " +
        "Reply as JSON: {\"picks\": [{\"look\": \"L1\", \"reason\": \"...\"}]}.";

    internal static string Prompt(IReadOnlyList<RankGroup> groups, IReadOnlyList<Garment> wardrobe, string? context, StyleProfile? profile)
    {
        var n = 0;
        var payload = groups.Select(g => new
        {
            group = g.Label,
            pick = g.Count,
            candidates = g.Candidates.Select(l => new
            {
                key = $"L{++n}",
                pieces = l.Pieces.Select(p => wardrobe.FirstOrDefault(w => w.Id == p.GarmentId)).OfType<Garment>()
                    .Select(w => string.Join(", ", new[] { w.Name, Pairing.Of(w).Kind.Replace('-', ' '), w.Color, w.Brand, w.Fabric }.Where(x => !string.IsNullOrWhiteSpace(x)))),
                caution = l.Caution,
            }),
        });
        return JsonSerializer.Serialize(new
        {
            context,
            likes = profile?.LikedColors,
            avoids = profile?.AvoidedColors,
            groups = payload,
        });
    }

    public static IReadOnlyList<IReadOnlyList<Look>> RuleOrder(IReadOnlyList<RankGroup> groups) =>
        groups.Select(g => (IReadOnlyList<Look>)g.Candidates.Take(g.Count).ToList()).ToList();

    // Checks the model's answer against what it was offered. Keys run L1, L2... across all the groups in order. Picks
    // for keys that weren't offered, or offered in another group, are dropped; a group the model under-fills is
    // topped up in rule order. Null when nothing usable came back.
    public static IReadOnlyList<IReadOnlyList<Look>>? Apply(IReadOnlyList<RankGroup> groups, string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return null;
        var offered = new Dictionary<string, (int Group, Look Look)>(StringComparer.OrdinalIgnoreCase);
        var n = 0;
        for (var i = 0; i < groups.Count; i++)
            foreach (var look in groups[i].Candidates) offered[$"L{++n}"] = (i, look);

        List<(string Key, string? Reason)> picks;
        try
        {
            using var doc = JsonDocument.Parse(content);
            if (!doc.RootElement.TryGetProperty("picks", out var list) || list.ValueKind != JsonValueKind.Array) return null;
            picks = list.EnumerateArray()
                .Where(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("look", out var k) && k.ValueKind == JsonValueKind.String)
                .Select(p => (p.GetProperty("look").GetString()!.Trim(),
                    p.TryGetProperty("reason", out var r) && r.ValueKind == JsonValueKind.String ? Clean(r.GetString()) : null))
                .ToList();
        }
        catch (JsonException) { return null; }

        var chosen = groups.Select(_ => new List<Look>()).ToList();
        var deferred = groups.Select(_ => new List<Look>()).ToList();
        var any = false;
        foreach (var (key, reason) in picks)
        {
            if (!offered.TryGetValue(key, out var hit) || groups[hit.Group].Kit) continue;
            var into = chosen[hit.Group];
            if (into.Count >= groups[hit.Group].Count || into.Any(l => l.Key == hit.Look.Key)) continue;
            var said = reason is not null && !Mentions(reason, hit.Look) ? reason : null;
            var notes = said is null ? hit.Look.Notes : hit.Look.Caution is { } caution ? [caution, said] : [said];
            // A pick that's an earlier pick with one piece swapped waits until the group has nothing more different.
            if (into.Any(l => !StyleEngine.Distinct(hit.Look, l))) deferred[hit.Group].Add(hit.Look with { Notes = notes });
            else into.Add(hit.Look with { Notes = notes });
            any = true;
        }
        if (!any) return null;
        for (var i = 0; i < groups.Count; i++)
        {
            foreach (var look in groups[i].Candidates)
            {
                if (chosen[i].Count >= groups[i].Count) break;
                if (chosen[i].All(l => l.Key != look.Key && StyleEngine.Distinct(look, l))) chosen[i].Add(look);
            }
            foreach (var look in deferred[i])
            {
                if (chosen[i].Count >= groups[i].Count) break;
                if (chosen[i].All(l => l.Key != look.Key)) chosen[i].Add(look);
            }
            foreach (var look in groups[i].Candidates)
            {
                if (chosen[i].Count >= groups[i].Count) break;
                if (chosen[i].All(l => l.Key != look.Key)) chosen[i].Add(look);
            }
            // A reserved look the rules would have shown (the suit for work) stays, in place of the model's last pick.
            foreach (var look in groups[i].Candidates.Take(groups[i].Count).Where(l => l.Reserved))
            {
                if (chosen[i].Any(l => l.Key == look.Key)) continue;
                if (chosen[i].Count >= groups[i].Count) chosen[i].RemoveAt(chosen[i].Count - 1);
                chosen[i].Add(look);
            }
        }
        return chosen.Select(c => (IReadOnlyList<Look>)c).ToList();
    }

    // One sentence, no markup, ending in a period, short enough to sit under a look.
    private static string? Clean(string? reason)
    {
        var text = Whitespace().Replace(reason ?? "", " ").Trim().Trim('"', '*', '-', ' ');
        if (text.Length == 0 || Filler().IsMatch(text)) return null;
        if (text.Length > 160) text = text[..Math.Max(text.LastIndexOf(' ', 157), 100)].TrimEnd(',', ';', ':') + "…";
        return char.ToUpperInvariant(text[0]) + text[1..] + (text[^1] is '.' or '…' or '?' ? "" : ".");
    }

    // Kinds of piece a reason can name, and the words that show the look has one. A reason that names a blazer the
    // look doesn't have describes some other outfit.
    private static readonly (Regex Said, Regex Worn)[] Kinds =
    [
        (Word("blazers?|sport coats?"), Word("blazer|sport coat|suit jacket")),
        (Word("ties?"), Word("tie|necktie|bow tie")),
        (Word("belts?"), Word("belt")),
        (Word("scarf|scarves"), Word("scarf")),
        (Word("parkas?"), Word("parka")),
        (Word("shells?|rain jackets?|raincoats?"), Word("shell|rain jacket|raincoat|rain coat")),
        (Word("topcoats?|overcoats?"), Word("topcoat|overcoat|coat")),
        (Word("sweaters?|jumpers?|knits?|knitwear|cardigans?|cashmere|merino"), Word("sweater|jumper|knit|cardigan|cashmere|merino")),
        // A crewneck sweatshirt isn't a hoodie, so a reason calling it one is about some other look.
        (Word("hoodies?"), Word("hoodie|hoody|hooded")),
        (Word("sweatshirts?"), Word("sweatshirt|sweat shirt")),
        (Word("boots?"), Word("boots?")),
        (Word("sneakers?|trainers?"), Word("sneakers?|trainers?")),
        (Word("loafers?"), Word("loafers?")),
        (Word("jeans|denim"), Word("jeans|denim")),
        (Word("chinos|khakis"), Word("chinos?|khakis?")),
        (Word("trousers|slacks"), Word("trousers?|pants|slacks|suit")),
        (Word("shorts"), Word("shorts")),
        (Word("tees?|t-shirts?"), Word("tee|t-shirt")),
        (Word("flannel"), Word("flannel")),
        (Word("polos?"), Word("polo")),
        (Word("collars?|collared"), Word("(?<!t-)shirt|oxford|poplin|polo|flannel")),
        (Word("dress shoes|oxfords|derbies|brogues"), Word("oxfords|derby|derbies|brogues?|dress shoes?|loafers?|monks?")),
        (Word("watch"), Word("watch")),
        (Word("sunglasses|shades"), Word("sunglasses|wayfarers?|aviators?")),
        (Word("caps?|beanies?|toques?|hats?"), Word("cap|beanie|toque|hat")),
    ];

    private static Regex Word(string alternatives) => new($@"\b(?:{alternatives})\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool Mentions(string reason, Look look)
    {
        var worn = string.Join(" | ", look.Pieces.Select(p => $"{p.Name} {p.Category}"));
        return Kinds.Any(k => k.Said.IsMatch(reason) && !k.Worn.IsMatch(worn));
    }

    // Reasons that say nothing a person could act on. The look keeps its rule note instead.
    [GeneratedRegex(@"(\b(?<!as )well\b|\bnicely\b|\bcreat(e|es|ed|ing)\b|\bsoften(s|ed|ing)?\b|\bcomplement(s|ed|ing|ary)?\b|\bbalanc(e|es|ed|ing)\b|\bcohesive\b|\beffortless(ly)?\b|\belevat(e|es|ed|ing)\b|\bversatile\b|\btimeless\b|\bperfect(ly)?\b|\bseason-appropriate\b|\bstylish\b|\bharmon(y|ious|i[sz]es?)\b|\bsuit(s|ed|able)? (the )?(mild |cool |cold |wet |rainy )?(drizzle|rain|weather|temperature|conditions|chill)\b|°[FC]|\bprotection\b|\bbreathab|\bblend(s|ed|ing)?\b|\brefined\b|\btextures?\b|\bpairs? (softly|nicely|easily|seamlessly|with)\b|\bfits the (drizzle|rain|weather)\b|\bfor a [^.]*\b(feel|vibe)\b|\bthe (overall )?look\b)", RegexOptions.IgnoreCase)]
    private static partial Regex Filler();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Whitespace();
}
