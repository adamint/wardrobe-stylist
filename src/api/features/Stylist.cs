using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record StylistInput(string? Message, List<Guid>? Context, Guid? ConversationId);
public sealed record RateInput(List<Guid>? GarmentIds, Guid? OutfitId, string? Occasion);
// AutoCheckReceipts is accepted and ignored: nothing checks receipts automatically, so the setting was withdrawn.
public sealed record ProfileInput(List<string>? LikedColors, List<string>? AvoidedColors, List<string>? Palette, List<string>? Notes, bool? AllowAiProcessing, bool? AutoCheckReceipts, string? PaletteNotes, List<Measurement>? Measurements = null);

// Structured results are returned as cards so both the app and ChatGPT can render real, editable items.
public sealed record Card(string Type, object Data);

public sealed partial class StylistService(
    CloakroomDb db, CurrentAccount current, OutfitService outfits, TodayService today,
    GarmentService garments, SizingService sizing, WeatherService weather, LinkBuilder links, IConfiguration config, IHttpClientFactory http,
    ILogger<StylistService> logger, AiBudget budget)
{
    public async Task<object> ListAsync() =>
        await db.Conversations.AsNoTracking().OrderByDescending(c => c.UpdatedAt)
            .Select(c => new { c.Id, c.Title, c.UpdatedAt, count = c.Messages.Count }).ToListAsync();

    public async Task<Conversation> FindAsync(Guid id) =>
        await db.Conversations.FirstOrDefaultAsync(c => c.Id == id) ?? throw new ServiceException("Conversation not found.", 404);

    public object View(Conversation c) => new
    {
        c.Id,
        c.Title,
        context = c.ContextGarmentIds,
        messages = c.Messages.Select(m => new
        {
            m.Id, m.Role, m.Text, m.At,
            cards = m.Cards is null ? (JsonElement?)null : JsonSerializer.Deserialize<JsonElement>(m.Cards),
        }),
        link = links.Conversation(c.Id),
    };

    public async Task DeleteAsync(Guid id)
    {
        db.Conversations.Remove(await FindAsync(id));
        await db.SaveChangesAsync();
    }

    public async Task<Conversation> SendAsync(StylistInput input)
    {
        var text = (input.Message ?? "").Trim();
        if (text.Length == 0) throw new ServiceException("Type a message.");
        if (text.Length > 4000) throw new ServiceException("That message is too long.");

        var conversation = input.ConversationId is { } cid ? await FindAsync(cid) : null;
        if (conversation is null)
        {
            conversation = new Conversation { OwnerId = current.Id, Title = text.Length > 60 ? text[..57] + "…" : text };
            db.Conversations.Add(conversation);
        }

        if (input.Context is not null)
        {
            var ids = input.Context.Distinct().Take(8).ToList();
            var owned = await db.Garments.Where(g => ids.Contains(g.Id)).Select(g => g.Id).ToListAsync();
            conversation.ContextGarmentIds = owned;
        }

        conversation.Messages.Add(new ChatMessage { Role = "user", Text = text });
        var (reply, cards) = await RespondAsync(text, conversation);
        conversation.Messages.Add(new ChatMessage
        {
            Role = "assistant",
            Text = reply,
            Cards = cards.Count > 0 ? JsonSerializer.Serialize(cards, JsonSerializerOptions.Web) : null,
        });
        conversation.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return conversation;
    }

    private async Task<(string Reply, List<Card> Cards)> RespondAsync(string text, Conversation conversation)
    {
        var lower = text.ToLowerInvariant();
        var context = conversation.ContextGarmentIds;
        var occasion = DetectOccasion(lower);

        try
        {
            if (RememberPattern().Match(text) is { Success: true } remember)
            {
                var note = remember.Groups["note"].Value.Trim().TrimEnd('.');
                return ($"Want me to remember \"{note}\"? I'll only save it if you confirm.",
                    [new Card("preference", new { note, saved = false })]);
            }

            var shownLooks = LastLooksOccasion(conversation);
            var intent = Route(text, context.Count, shownLooks is not null);
            if (intent == Intent.Size)
            {
                var category = CategoryIn(lower);
                if (category is null) return ("What are you buying? Tell me the kind of piece and the brand, like \"Uniqlo shirt\" or \"Nike running shoes\".", []);
                var brand = await BrandInAsync(text);
                var advice = await sizing.AdviseAsync(brand, category);
                var suggestion = ((dynamic)advice).suggestion as string;
                return (suggestion is null
                        ? "I don't have a verified size for that yet. Mark pieces that fit well on their garment page, or add sizes you know in Wardrobe → Sizes."
                        : $"I'd start with {suggestion}" + (brand is null ? "." : $" for {brand}."),
                    [new Card("sizing", advice)]);
            }

            if (intent == Intent.Trip)
            {
                var destination = DestinationPattern().Match(text) is { Success: true } m ? m.Groups["place"].Value.Trim().TrimEnd('.', '?', '!') : null;
                return ((destination is null ? "Let's plan it." : $"Let's plan {destination}.")
                        + " The trip planner asks where you're going and what you'll do, then suggests outfits for each day.",
                    [new Card("trip-start", new { place = destination })]);
            }

            if (intent == Intent.Compare)
            {
                return ((context.Count > 3 ? "The first three, side by side." : "Side by side.") + " The rows that differ are highlighted.",
                    [new Card("comparison", await garments.CompareAsync(context.Take(3).ToList()))]);
            }

            var onMe = Mentions(lower, "mockup", "mock up", "mock-up", "visualiz", "visualis", "see it on", "see this on", "see them on", "on me");
            if (intent == Intent.Style)
            {
                var ids = context;
                if (ids.Count == 0)
                {
                    var (term, named) = await NamedPieceAsync(lower);
                    if (named is null)
                        return (term.Length == 0
                            ? "Which piece? Pick it with Add pieces, or name it, like \"what goes with my white oxford\"."
                            : $"I couldn't find \"{term}\" in your wardrobe. Pick the piece with Add pieces instead.", []);
                    ids = [named.Value];
                }
                var (reply, result) = await StyleTheseAsync(ids, occasion);
                return (onMe ? reply + " Choose See it on me under a look to see it on you." : reply, [new Card("styled", result)]);
            }

            if (intent == Intent.Rate)
            {
                if (context.Count == 0) return ("Pick the pieces you're wearing and I'll give you feedback on the whole outfit.", []);
                // One piece isn't an outfit to rate. Show what it goes with instead.
                if (context.Count == 1)
                {
                    var (styledReply, styled) = await StyleTheseAsync(context, occasion);
                    return (styledReply + " Pick the rest of what you're wearing and ask again to rate the whole outfit.", [new Card("styled", styled)]);
                }
                var rating = await RateAsync(new RateInput(context, null, occasion));
                return (((dynamic)rating).summary, [new Card("rating", rating)]);
            }

            if (intent == Intent.Gaps)
            {
                var gaps = await today.GapsAsync();
                return ("These gaps block outfits you want to wear.", [new Card("gaps", gaps)]);
            }

            if (intent == Intent.Palette)
            {
                return ("From your wardrobe and preferences. A daylight photo in Find my colors is more accurate.",
                    [new Card("palette", await PaletteAsync())]);
            }

            if (intent == Intent.Find)
            {
                var term = SearchTerm(lower);
                var found = (IEnumerable<object>)await garments.ListAsync("active", null, term, null, null);
                var list = found.Take(12).ToList();
                return (list.Count == 0 ? $"I couldn't find anything matching \"{term}\"." : $"Found {list.Count} in your wardrobe.",
                    list.Count == 0 ? [] : [new Card("garments", list)]);
            }

            // Outfit requests go to the style engine, so the looks follow its rules and the weather. Open questions go to the model.
            if (intent == Intent.Open && await TryModelAsync(text, conversation) is { } modelReply) return modelReply;

            // Default: dress for the stated or inferred occasion, with today's weather when it's about today.
            var useWeather = !Mentions(lower, "tomorrow", "next week", "weekend");
            // A follow-up to looks ("something more relaxed") adjusts the occasion they were for.
            if (occasion is null && shownLooks is not null) occasion = Refine(shownLooks, lower);
            var generated = await outfits.GenerateAsync(new GenerateInput(occasion ?? "casual", context, conversation.Messages.Count, 2, useWeather));
            var label = Occasions.Get(occasion).Label.ToLowerInvariant();
            var looks = ((IEnumerable<dynamic>)((dynamic)generated).looks).ToList();
            var count = looks.Count(l => ((IEnumerable<object>)l.pieces).Any());
            var activity = Occasions.Get(occasion).IsActivity;
            if (count == 0 && activity && looks.FirstOrDefault() is { } empty && ((IEnumerable<string>)empty.missingItems).ToList() is { Count: > 0 } kitNeeded)
                return ($"Nothing in your wardrobe is made for {label} yet. You'd want {string.Join(", ", kitNeeded).ToLowerInvariant()}. Add pieces you own, or keep these on your shopping list.",
                    [new Card("looks", generated)]);
            if (count == 0) return ("I couldn't build a complete look for that yet. Add a few more pieces and try again.", []);
            var kit = activity && looks.Any(l => ((IEnumerable<string>)l.missingItems).Any()) ? " Anything you don't own for it is listed under the look." : "";
            return ((count == 1 ? "One option" : $"{count} options") + $" for {label}" + (useWeather ? ", dressed for today's weather." : ".") + kit
                    + (onMe ? " Choose See it on me under a look to see it on you." : ""),
                [new Card("looks", generated)]);
        }
        catch (ServiceException ex)
        {
            return (ex.Message, []);
        }
    }

    // "What goes with these?" builds every look around all the chosen pieces.
    private async Task<(string Reply, object Card)> StyleTheseAsync(IReadOnlyList<Guid> ids, string? occasion)
    {
        var (chosen, clashes, results) = await outfits.StyleTogetherAsync(ids, occasion);
        var reply = chosen.Count == 1
            ? "Looks built around that piece."
            : clashes.Count == 0
                ? $"Looks built around all {chosen.Count} pieces."
                : $"Looks built around your {chosen.Count} pieces. "
                    + string.Join(" ", clashes.Select(c => $"The {string.Join(" and the ", c.Select(OutfitService.NameOf))} can't go in one look, so there's a look with each."));
        return (reply, new
        {
            garment = new { chosen[0].Id, chosen[0].Name },
            garments = chosen.Select(g => new { g.Id, g.Name }),
            results,
        });
    }

    private async Task<string?> BrandInAsync(string text)
    {
        var brands = await db.Garments.Where(g => g.Brand != null).Select(g => g.Brand!).Distinct()
            .Concat(db.SizeEntries.Where(e => e.Brand != null).Select(e => e.Brand!).Distinct()).ToListAsync();
        var known = brands.Distinct(StringComparer.OrdinalIgnoreCase).OrderByDescending(b => b.Length)
            .FirstOrDefault(b => text.Contains(b, StringComparison.OrdinalIgnoreCase));
        if (known is not null) return known;
        return BrandPattern().Match(text) is { Success: true } m ? m.Groups["brand"].Value.Trim() : null;
    }

    public enum Intent { Remember, Size, Trip, Compare, Style, Rate, Gaps, Palette, Find, Outfit, Open }

    private static readonly string[] StyleWords =
    [
        "style this", "style these", "style it", "style them", "style my", "style the", "how to style", "how do i style", "how should i style",
        "how can i style", "goes with", "go with", "goes well with", "pair with", "pairs with", "match with", "matches with", "wear with",
        "how to wear", "how do i wear", "how should i wear", "how can i wear", "ways to wear", "outfit with", "outfits with", "look with",
        "looks with", "built around", "mockup", "mock up", "mock-up", "visualiz", "visualis", "see it on", "see this on", "see them on",
    ];

    // Which kind of answer a message wants. Specific requests are checked before broad ones, and a request to wear
    // something always beats the words that only sound like another feature ("going to dinner" isn't a trip, and
    // "an outfit for shopping" isn't a shopping list).
    internal static Intent Route(string text, int context, bool afterLooks = false)
    {
        var lower = text.ToLowerInvariant();
        if (RememberPattern().IsMatch(text)) return Intent.Remember;
        if (Mentions(lower, "what size", "which size", "my size", "size in", "size for", "sizing", "size should", "size to get", "size do i")) return Intent.Size;
        var dressing = Mentions(lower, "wear", "outfit", "dress me", "dressed", "dress for", "put together", "a look", "looks for", "look for", "generate", "suggest");
        // Right after looks, a new occasion or a nudge ("more relaxed", "something else") asks for more looks; "why" asks about them.
        dressing |= afterLooks && !Mentions(lower, "why", "how come", "explain", "what makes")
            && (DetectOccasion(lower) is not null || Mentions(lower, RefineWords));
        if (Mentions(lower, "pack", "trip", "vacation", "itinerar") || GoingToPlace().IsMatch(text) || (Mentions(lower, "travel") && !dressing)) return Intent.Trip;
        if (context >= 2 && Mentions(lower, "compare", "versus", " vs", "which is better", "which one", "which should", "which would", "better for", "difference")) return Intent.Compare;
        if (Mentions(lower, StyleWords) && (context >= 1 || !Mentions(lower, "mockup", "mock up", "mock-up", "visualiz", "visualis"))) return Intent.Style;
        // "What do you think I should wear?" asks for an outfit; "what do you think?" about chosen pieces asks for a rating.
        if (Mentions(lower, "rate", "rating", "how does this look", "how do i look", "feedback", "is this outfit")
            || (context >= 1 && Mentions(lower, "how's this", "does this work", "does it work", "is this ok", "is this okay", "is this good", "is it ok",
                "is it good", "what do you think", "thoughts on", "your thoughts", "verdict", "score")))
            return Intent.Rate;
        if (!dressing && Mentions(lower, "gap", "missing", "should i buy", "what to buy", "need to buy", "shopping list", "shopping")) return Intent.Gaps;
        if (Mentions(lower, "my colors", "color palette", "what colors suit", "which colors suit", "colors suit me")) return Intent.Palette;
        if (!dressing && Mentions(lower, "find", "show me", "do i have", "search", "list my", "where is", "where's")) return Intent.Find;
        if (dressing || Mentions(lower, "mockup", "mock up", "mock-up", "visualiz", "visualis")) return Intent.Outfit;
        return Intent.Open;
    }

    private static readonly string[] Relaxed = ["relaxed", "casual", "less formal", "less dressy", "dress it down", "dressed down", "laid back", "laid-back", "comfier", "comfortable"];
    private static readonly string[] Dressier = ["dressier", "smarter", "more formal", "sharper", "dress it up", "dressed up", "fancier", "more polished"];
    private static readonly string[] RefineWords =
        [.. Relaxed, .. Dressier, "something else", "another", "other option", "others", "different", "again", "more options", "more ideas", "instead"];

    // The occasion of the most recent looks, unless a later reply moved on to something else (a trip, a rating).
    // Answers in between that only point at pieces ("why does that work?") keep the looks in play.
    internal static string? LastLooksOccasion(Conversation conversation)
    {
        foreach (var message in Enumerable.Reverse(conversation.Messages))
        {
            if (message.Role != "assistant" || message.Cards is null) continue;
            try
            {
                var types = JsonSerializer.Deserialize<JsonElement>(message.Cards).EnumerateArray()
                    .Select(c => c.TryGetProperty("type", out var t) ? t.GetString() : null).ToList();
                if (!types.Contains("looks"))
                {
                    if (types.All(t => t == "garments")) continue;
                    return null;
                }
                var looks = JsonSerializer.Deserialize<JsonElement>(message.Cards).EnumerateArray().First(c => c.GetProperty("type").GetString() == "looks");
                return looks.TryGetProperty("data", out var data) && data.TryGetProperty("occasion", out var o) && o.GetString() is { Length: > 0 } key ? key : "casual";
            }
            catch (JsonException) { return null; }
        }
        return null;
    }

    // One step down or up from the occasion the last looks were for; otherwise the same occasion again.
    internal static string Refine(string previous, string lower)
    {
        if (Mentions(lower, Dressier))
            return previous switch
            {
                "casual" or "errands" or "work-from-home" => "date",
                "social" => "dinner-party",
                "date" => "dinner-party",
                "work" or "dinner-party" => "business",
                "business" => "formal",
                _ => previous,
            };
        if (Mentions(lower, Relaxed))
            return previous switch
            {
                "formal" => "business",
                "wedding" => "dinner-party",
                "business" => "work",
                "dinner-party" => "date",
                "date" or "social" or "work" or "winter-day" or "travel" => "casual",
                _ => previous,
            };
        return previous;
    }

    // "What goes with my navy chinos" names the piece instead of picking it: the words after the request find it.
    private async Task<(string Term, Guid? Id)> NamedPieceAsync(string lower)
    {
        var at = StyleWords.Select(w => (w, i: lower.LastIndexOf(w, StringComparison.Ordinal))).Where(x => x.i >= 0).MaxBy(x => x.i);
        var phrase = at.w is null ? lower : lower[(at.i + at.w.Length)..];
        var term = SearchTerm(Regex.Replace(phrase, @"\b(tonight|today|tomorrow|for (?:a |the )?\w+(?:[- ]\w+)?)\s*[?.!]*$", ""));
        if (term.Length == 0) return (term, null);
        return (term, await GarmentService.Matching(db.Garments.Where(g => g.Status == GarmentStatus.Active), term)
            .OrderByDescending(g => g.WearCount).Select(g => (Guid?)g.Id).FirstOrDefaultAsync());
    }

    [GeneratedRegex(@"\bgoing to (?!The\b|A\b|An\b|My\b)[A-Z]")]
    private static partial Regex GoingToPlace();

    [GeneratedRegex(@"\b(?:from|at|by|in)\s+(?<brand>[A-Z][\w&.'-]*(?:\s+[A-Z][\w&.'-]*){0,2})")]
    private static partial Regex BrandPattern();

    [GeneratedRegex(@"\b(hik\w*|trek\w*|trail run\w*|running|jog\w*|gym|workout|swim\w*|beach|pool|ski|skiing|snowboard\w*|cycl\w*|bike|biking|yoga|pilates|tennis|pickleball|climb\w*|boulder\w*|danc\w*|salsa|ballet|ballroom|tango|bachata|zumba)\b")]
    private static partial Regex ActivityWord();

    // The first known category named in free text, so "long-sleeve shirts" reads as "long sleeve shirt" and "jerseys" as "jersey".
    // KnownCategories lists longer names first, so "bike jersey" wins over "jersey".
    internal static string? CategoryIn(string lower)
    {
        var text = Regex.Replace(lower, @"\blong[- ]sleeved?\b", "long sleeve");
        return Slots.KnownCategories.FirstOrDefault(c => Regex.IsMatch(text, $@"\b{Regex.Escape(c)}s?\b"));
    }

    // Request words match at the start of a word, so "generate" isn't "rate" and "update" isn't "date". Endings can vary:
    // "visualiz" covers visualize and visualization.
    public static bool Mentions(string lower, params string[] terms) =>
        terms.Any(t => char.IsLetter(t[0]) ? Regex.IsMatch(lower, $@"(?<![\p{{L}}]){Regex.Escape(t)}") : lower.Contains(t));

    internal static string? DetectOccasion(string lower)
    {
        if (Mentions(lower, "errand", "grocer", "shopping")) return "errands";
        if (ActivityWord().Match(lower) is { Success: true } activity && Occasions.ActivityKey(activity.Value) is { } key) return key;
        // Drinks after work or a work party is a social event, but a wedding party or a black-tie event isn't.
        if (!Mentions(lower, "wedding", "formal", "black tie", "black-tie", "gala", "business", "dinner"))
        {
            if (Mentions(lower, "party", "parties", "trivia", "social", "birthday", "happy hour", "game night", "concert", "drinks",
                "mixer", "meetup", "gathering", "get together", "get-together", "night out", "event")) return "social";
        }
        foreach (var o in Occasions.All)
        {
            if (Mentions(lower, o.Key.Replace('-', ' '), o.Label.ToLowerInvariant())) return o.Key;
        }
        if (Mentions(lower, "office", "meeting", "interview")) return lower.Contains("interview") ? "business" : "work";
        if (Mentions(lower, "dinner", "party")) return "dinner-party";
        if (Mentions(lower, "cold", "snow", "freezing")) return "winter-day";
        if (Mentions(lower, "hike", "walk", "park")) return "outdoor";
        if (Mentions(lower, "errand", "grocer")) return "errands";
        return null;
    }

    // Keeps color, pattern, fabric and garment words. Only the request phrasing is dropped, because search needs
    // every word to match, so a stray "all" in "find all blue shirts" would match nothing.
    internal static string SearchTerm(string lower)
    {
        var t = Regex.Replace(lower, @"\b(find|finding|show|showing|list|search|searching|look|looking|see|get|give|me|us|i|we|you|do|does|have|has|own|got|can|could|would|will|want|need|like|please|for|of|to|my|our|any|anything|all|every|everything|each|some|something|which|what|there|here|a|an|the|in|wardrobe|closet|with|that|those|these|are|is|clothes|clothing|items|pieces|things|stuff)\b", " ");
        return string.Join(' ', Regex.Replace(t, @"[^\w\s&'-]", " ").Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    // What the model provider sees. When the person selected pieces for this conversation, only those go out,
    // as the picker promises; otherwise the active wardrobe does.
    internal static IQueryable<Garment> SharedWithModel(IQueryable<Garment> garments, IReadOnlyCollection<Guid> context)
    {
        var active = garments.Where(g => g.Status == GarmentStatus.Active);
        var ids = context.ToList();
        return ids.Count == 0 ? active : active.Where(g => ids.Contains(g.Id));
    }

    // Optional model provider. Off unless configured, and Never used for someone who turned AI off in Settings.
    private async Task<(string, List<Card>)?> TryModelAsync(string text, Conversation conversation)
    {
        var endpoint = config["Cloakroom:Ai:Endpoint"];
        var key = config["Cloakroom:Ai:Key"];
        var model = config["Cloakroom:Ai:Model"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model)) return null;
        var profile = await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync();
        if (profile?.AiOptOut == true) return null;
        if (!await budget.TryUseAsync(AiKind.Text)) return null;

        var wardrobe = await SharedWithModel(db.Garments.AsNoTracking(), conversation.ContextGarmentIds)
            .Select(g => new { g.Id, g.Name, g.Category, g.Color, g.Pattern, g.Formality, g.Occasions }).ToListAsync();
        var system = "You are a concise personal stylist. Only recommend garments from the provided wardrobe, by id. " +
                     "Write in American English (color, favorite, pants, sneakers, sweater, jewelry) and give temperatures in Fahrenheit. " +
                     (conversation.ContextGarmentIds.Count > 0 ? "The person chose to share only these pieces, so don't assume anything else they own. " : "") +
                     "Reply as JSON: {\"reply\": string, \"garmentIds\": [ids]}. Wardrobe: " + JsonSerializer.Serialize(wardrobe) +
                     " Preferences: " + JsonSerializer.Serialize(new { profile.LikedColors, profile.AvoidedColors, profile.Notes });
        try
        {
            var client = http.CreateClient("weather");
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/chat/completions");
            request.Headers.Authorization = new("Bearer", key);
            request.Content = JsonContent.Create(new
            {
                model,
                response_format = new { type = "json_object" },
                messages = new object[] { new { role = "system", content = system } }
                    .Concat(conversation.Messages.TakeLast(8).Select(m => new { role = m.Role, content = m.Text })),
            });
            using var response = await client.SendAsync(request);
            if (!response.IsSuccessStatusCode) return null;
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var content = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
            using var parsed = JsonDocument.Parse(content);
            var reply = parsed.RootElement.Str("reply") ?? "";
            // Anything the model names must resolve to a real garment in this wardrobe.
            var ids = parsed.RootElement.TryGetProperty("garmentIds", out var arr)
                ? arr.EnumerateArray().Select(e => Guid.TryParse(e.GetString(), out var g) ? g : Guid.Empty).Where(g => wardrobe.Any(w => w.Id == g)).ToList()
                : [];
            var cards = new List<Card>();
            if (ids.Count > 0)
            {
                var items = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id)).ToListAsync();
                cards.Add(new Card("garments", items.Select(g => garments.Summary(g)).ToList()));
            }
            return (reply, cards);
        }
        catch (Exception ex)
        {
            logger.LogInformation("Stylist model unavailable: {Message}", ex.Message);
            return null;
        }
    }

    public async Task<object> RateAsync(RateInput input)
    {
        var ids = input.GarmentIds ?? [];
        if (input.OutfitId is { } oid)
        {
            var o = await db.Outfits.AsNoTracking().FirstOrDefaultAsync(x => x.Id == oid) ?? throw new ServiceException("Outfit not found.", 404);
            ids = o.Items.Select(i => i.GarmentId).ToList();
            input = input with { Occasion = input.Occasion ?? o.Occasion };
        }
        var items = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id)).ToListAsync();
        if (items.Count == 0) throw new ServiceException("Choose the pieces you want feedback on.");

        var occasion = Occasions.Get(input.Occasion);
        var (weatherNow, _, _) = await weather.TodayAsync();
        var observations = new List<string>();
        var score = 7.0;

        var colors = items.Where(i => !Palette.IsNeutral(i.Color)).ToList();
        if (colors.Count == 0) observations.Add("Color: an all-neutral palette. Calm and easy, but one point of color would add interest.");
        else if (colors.Count == 1)
        {
            var piece = Categories.Normalize(colors[0].Category);
            var verb = piece.EndsWith('s') && !piece.EndsWith("ss") ? "are" : "is";
            observations.Add(items.Count == 1
                ? $"Color: the {colors[0].Color} {piece} {verb} the color. Keep the rest neutral."
                : $"Color: the {colors[0].Color} {piece} {verb} a clear focal point against neutrals.");
            score += 1;
        }
        else { observations.Add($"Color: {string.Join(" and ", colors.Select(c => c.Color))} compete. Let one lead."); score -= 1.5; }

        var patterns = items.Where(i => Palette.IsPatterned(i.Pattern)).ToList();
        if (patterns.Count > 1) { observations.Add("Pattern: two patterns together. Fine if their scales differ clearly, risky if they're similar."); score -= 1; }

        var slots = items.Select(i => Slots.ForCategory(i.Category)).ToList();
        var silhouette = slots.Contains("outerwear") || slots.Contains("layer")
            ? "Silhouette: layered. Make sure the outer layer is the longest or clearly shorter, not nearly the same length."
            : "Silhouette: simple and unlayered.";
        observations.Add(silhouette);
        if (slots.Contains("suit") && (slots.Contains("bottom") || items.Any(StyleEngine.IsTailoredJacket)))
        {
            observations.Add("Suit: it already brings its own pants and jacket. Drop the separate ones.");
            score -= 2;
        }
        else if (slots.Contains("suit") && !slots.Contains("top")) observations.Add("Suit: it needs a shirt under the jacket.");

        var accessories = items.Where(Accessories.IsAccessory).ToList();
        if (Accessories.Problem(accessories) is { } problem) { observations.Add($"Accessories: {problem}"); score -= 1; }
        else if (accessories.Count > 0)
            observations.Add($"Accessories: the {Accessories.Describe(accessories)} {(accessories.Count == 1 ? "finishes" : "finish")} the look.");

        var formalities = items.Select(i => Occasions.Formality(i.Formality)).Where(f => f >= 0).ToList();
        if (formalities.Count > 0)
        {
            var avg = formalities.Average();
            if (avg < occasion.MinFormality - 0.5) { observations.Add($"Formality: a bit casual for {occasion.Label.ToLowerInvariant()}."); score -= 1.5; }
            else if (avg > occasion.MaxFormality + 0.5) { observations.Add($"Formality: dressier than {occasion.Label.ToLowerInvariant()} needs."); score -= 1; }
            else observations.Add($"Formality: right for {occasion.Label.ToLowerInvariant()}.");
            if (formalities.Max() - formalities.Min() >= 3) { observations.Add("The pieces sit at very different levels of formality."); score -= 1; }
        }

        if (weatherNow.TempHighC < 8 && !slots.Contains("outerwear")) { observations.Add($"Weather: {weatherNow.Summary}. You'll want a coat."); score -= 1; }
        if (weatherNow.PrecipChance >= 0.5 && items.Any(i => $"{i.Name} {i.Fabric}".Contains("suede", StringComparison.OrdinalIgnoreCase)))
            observations.Add($"Weather: {weatherNow.PrecipWord} is likely, and suede won't enjoy it.");

        // Suggest one swap that improves the look, holding everything else constant.
        var (wardrobe, profile, history, dismissed) = await outfits.ContextAsync();
        object? alternative = null;
        if (items.Count >= 2)
        {
            var weakest = colors.Count > 1 ? colors[^1] : patterns.Count > 1 ? patterns[^1] : null;
            if (weakest is not null)
            {
                var keep = items.Where(i => i.Id != weakest.Id).Select(i => i.Id).ToList();
                var look = StyleEngine.Suggest(wardrobe, new StyleRequest(occasion.Key, weatherNow, keep, 1, 1, [weakest.Id]), profile, history, dismissed).FirstOrDefault();
                var slot = Slots.ForCategory(weakest.Category);
                var weakestKind = Accessories.Kind(weakest).Kind;
                // A belt is swapped for a belt, not for a watch, now that a look can hold several accessories.
                var swap = look?.Pieces.FirstOrDefault(p => !keep.Contains(p.GarmentId) && p.GarmentId != weakest.Id && p.Slot == slot
                    && (slot != "accessory" || wardrobe.FirstOrDefault(g => g.Id == p.GarmentId) is { } g && Accessories.Kind(g).Kind == weakestKind));
                if (swap is not null) alternative = new { replace = new { weakest.Id, weakest.Name }, with = new { swap.GarmentId, swap.Name }, reason = swap.Reason };
            }
        }

        score = Math.Clamp(Math.Round(score), 1, 10);
        return new
        {
            score,
            summary = score >= 8 ? "This works well." : score >= 6 ? "Solid, with one thing to tweak." : "A couple of things are pulling against each other.",
            observations,
            alternative,
            occasion = occasion.Key,
            items = items.Select(i => garments.Summary(i)),
        };
    }

    public async Task<object> PaletteAsync()
    {
        var profile = await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync();
        var wardrobe = await db.Garments.AsNoTracking().Where(g => g.Status == GarmentStatus.Active && g.Color != null).ToListAsync();
        var worn = wardrobe.Where(g => g.WearCount > 0).GroupBy(g => g.Color!.ToLowerInvariant())
            .OrderByDescending(g => g.Sum(x => x.WearCount)).Take(6).Select(g => new { color = g.Key, wears = g.Sum(x => x.WearCount) });
        var owned = wardrobe.GroupBy(g => g.Color!.ToLowerInvariant()).OrderByDescending(g => g.Count()).Take(8).Select(g => new { color = g.Key, count = g.Count() });
        return new
        {
            liked = profile?.LikedColors ?? [],
            avoided = profile?.AvoidedColors ?? [],
            palette = profile?.Palette ?? [],
            notes = profile?.PaletteNotes,
            mostWorn = worn,
            mostOwned = owned,
            uncertainty = profile?.PaletteNotes is null
                ? "Based on what you own and wear. A daylight photo is more accurate."
                : "Photo-based estimates are sensitive to lighting and white balance. Edit the palette if it doesn't feel right.",
        };
    }

    public async Task<object> GetProfileAsync()
    {
        var p = await EnsureProfileAsync();
        return new { p.LikedColors, p.AvoidedColors, p.Palette, p.PaletteNotes, p.Notes, allowAiProcessing = !p.AiOptOut, measurements = p.Measurements.Select(m => new { m.Name, m.Value }), aiConfigured = !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:Endpoint"]) };
    }

    public async Task<StyleProfile> EnsureProfileAsync()
    {
        var p = await db.StyleProfiles.FirstOrDefaultAsync();
        if (p is null)
        {
            p = new StyleProfile { OwnerId = current.Id };
            db.StyleProfiles.Add(p);
            await db.SaveChangesAsync();
        }
        return p;
    }

    public async Task<object> UpdateProfileAsync(ProfileInput input)
    {
        var p = await EnsureProfileAsync();
        static List<string> Clean(List<string> v) => v.Select(x => x.Trim().ToLowerInvariant()).Where(x => x.Length > 0).Distinct().Take(40).ToList();
        if (input.LikedColors is not null) p.LikedColors = Clean(input.LikedColors);
        if (input.AvoidedColors is not null) p.AvoidedColors = Clean(input.AvoidedColors);
        if (input.Palette is not null) p.Palette = Clean(input.Palette);
        if (input.PaletteNotes is not null) p.PaletteNotes = string.IsNullOrWhiteSpace(input.PaletteNotes) ? null : input.PaletteNotes.Trim();
        if (input.Notes is not null) p.Notes = input.Notes.Select(n => n.Trim()).Where(n => n.Length > 0).Distinct().Take(50).ToList();
        if (input.AllowAiProcessing is bool ai) p.AiOptOut = !ai;
        if (input.Measurements is not null)
        {
            p.Measurements = input.Measurements
                .Where(m => !string.IsNullOrWhiteSpace(m.Name) && !string.IsNullOrWhiteSpace(m.Value))
                .GroupBy(m => m.Name.Trim().ToLowerInvariant())
                .Select(g => new Measurement { Name = g.Key[..Math.Min(40, g.Key.Length)], Value = g.Last().Value.Trim()[..Math.Min(60, g.Last().Value.Trim().Length)] })
                .Take(20).ToList();
        }
        p.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return await GetProfileAsync();
    }

    public async Task<object> RememberAsync(string note)
    {
        var p = await EnsureProfileAsync();
        if (!p.Notes.Contains(note.Trim())) p.Notes.Add(note.Trim());
        p.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return new { saved = true, notes = p.Notes };
    }

    [GeneratedRegex(@"^(?:please\s+)?(?:remember|note|save)\s+(?:that\s+)?(?<note>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RememberPattern();

    [GeneratedRegex(@"\b(?:to|for|in)\s+(?<place>[A-Z][\w'’\-]+(?:[\s,]+[A-Z][\w'’\-]+){0,3})")]
    private static partial Regex DestinationPattern();
}

internal static class StringExtensions
{
    public static bool ContainsAny(this string text, params string[] terms) => terms.Any(text.Contains);
}

public static class StylistEndpoints
{
    public static void MapStylistEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        api.MapGet("/stylist", (StylistService s) => s.ListAsync());
        api.MapGet("/stylist/{id:guid}", async (Guid id, StylistService s) => Results.Ok(s.View(await s.FindAsync(id))));
        api.MapPost("/stylist", async (StylistInput input, StylistService s) => Results.Ok(s.View(await s.SendAsync(input))));
        api.MapDelete("/stylist/{id:guid}", async (Guid id, StylistService s) => { await s.DeleteAsync(id); return Results.NoContent(); });
        api.MapPost("/rate", (RateInput input, StylistService s) => s.RateAsync(input));
        api.MapGet("/palette", (StylistService s) => s.PaletteAsync());
        api.MapGet("/profile", (StylistService s) => s.GetProfileAsync());
        api.MapPatch("/profile", (ProfileInput input, StylistService s) => s.UpdateProfileAsync(input));
        api.MapPost("/profile/remember", (RememberInput input, StylistService s) => s.RememberAsync(input.Note));

        api.MapGet("/portraits", (VisualizerService visualizer) => visualizer.PortraitsAsync());

        api.MapPost("/portraits", async (HttpRequest request, GarmentService garments, CloakroomDb db, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.FirstOrDefault() ?? throw new ServiceException("Choose a photo.");
            string? raw = form["view"];
            var view = string.IsNullOrWhiteSpace(raw) ? PortraitViews.Front
                : PortraitViews.Normalize(raw) ?? throw new ServiceException($"Choose a view: {PortraitViews.ViewChoices}.");
            var asset = await garments.StoreAsync(file.OpenReadStream(), "portrait", null, ct, view);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch
            {
                await garments.DiscardBlobsAsync([asset]);
                throw;
            }
            return Results.Ok(new { asset.Id, view });
        }).DisableAntiforgery();

        api.MapPatch("/portraits/{id:guid}", (Guid id, PortraitViewInput input, VisualizerService visualizer) => visualizer.SetPortraitViewAsync(id, input.View));

        api.MapDelete("/portraits/{id:guid}", async (Guid id, VisualizerService visualizer) =>
        {
            await visualizer.DeletePortraitAsync(id);
            return Results.NoContent();
        });
    }

    public sealed record RememberInput(string Note);
}
