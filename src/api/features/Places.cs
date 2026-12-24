using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Cloakroom.Api;

// One match from the place search. The label keeps the "Name, Region, CC" shape stored cities already use.
public sealed record PlaceCandidate(
    string Name, string? Region, string? Country, string? CountryCode, double Latitude, double Longitude, string? TimeZone,
    long? Population = null, string? FeatureCode = null)
{
    public string Label => string.Join(", ", new[] { Name, Region, CountryCode }.Where(s => !string.IsNullOrEmpty(s)));
}

// What someone typed, split into the city to search for and the qualifiers ("DC", "France") that pick between matches.
public sealed record PlaceQuery(string City, IReadOnlyList<string> Qualifiers);

public static class PlaceQueries
{
    public const int MaxLength = 100;
    public const int MaxResults = 6;

    private static readonly Dictionary<string, string> UsStates = new()
    {
        ["al"] = "alabama", ["ak"] = "alaska", ["az"] = "arizona", ["ar"] = "arkansas", ["ca"] = "california", ["co"] = "colorado",
        ["ct"] = "connecticut", ["de"] = "delaware", ["dc"] = "district of columbia", ["fl"] = "florida", ["ga"] = "georgia",
        ["hi"] = "hawaii", ["id"] = "idaho", ["il"] = "illinois", ["in"] = "indiana", ["ia"] = "iowa", ["ks"] = "kansas",
        ["ky"] = "kentucky", ["la"] = "louisiana", ["me"] = "maine", ["md"] = "maryland", ["ma"] = "massachusetts",
        ["mi"] = "michigan", ["mn"] = "minnesota", ["ms"] = "mississippi", ["mo"] = "missouri", ["mt"] = "montana",
        ["ne"] = "nebraska", ["nv"] = "nevada", ["nh"] = "new hampshire", ["nj"] = "new jersey", ["nm"] = "new mexico",
        ["ny"] = "new york", ["nc"] = "north carolina", ["nd"] = "north dakota", ["oh"] = "ohio", ["ok"] = "oklahoma",
        ["or"] = "oregon", ["pa"] = "pennsylvania", ["ri"] = "rhode island", ["sc"] = "south carolina", ["sd"] = "south dakota",
        ["tn"] = "tennessee", ["tx"] = "texas", ["ut"] = "utah", ["vt"] = "vermont", ["va"] = "virginia", ["wa"] = "washington",
        ["wv"] = "west virginia", ["wi"] = "wisconsin", ["wy"] = "wyoming", ["pr"] = "puerto rico",
    };

    private static readonly Dictionary<string, string> CountryAliases = new()
    {
        ["us"] = "us", ["usa"] = "us", ["u s"] = "us", ["u s a"] = "us", ["united states"] = "us", ["united states of america"] = "us", ["america"] = "us",
        ["uk"] = "gb", ["u k"] = "gb", ["great britain"] = "gb", ["britain"] = "gb", ["united kingdom"] = "gb",
        ["uae"] = "ae",
    };

    // Nicknames people type for big US cities, mapped to the city and its state.
    private static readonly Dictionary<string, (string City, string Region)> Nicknames = new()
    {
        ["dc"] = ("Washington", "dc"), ["washington dc"] = ("Washington", "dc"), ["washington d c"] = ("Washington", "dc"),
        ["district of columbia"] = ("Washington", "dc"),
        ["nyc"] = ("New York", "ny"), ["new york city"] = ("New York", "ny"),
        ["la"] = ("Los Angeles", "ca"), ["sf"] = ("San Francisco", "ca"), ["san fran"] = ("San Francisco", "ca"),
        ["philly"] = ("Philadelphia", "pa"), ["vegas"] = ("Las Vegas", "nv"), ["nola"] = ("New Orleans", "la"),
        ["slc"] = ("Salt Lake City", "ut"),
    };

    // Lowercase, no accents, punctuation as spaces: "Washington, D.C." and "washington dc" compare equal.
    public static string Key(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormD))
        {
            var category = CharUnicodeInfo.GetUnicodeCategory(c);
            if (category == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(c) ? char.ToLowerInvariant(c) : ' ');
        }
        return string.Join(' ', sb.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    // The searches to try, best guess first. Each is a city plus qualifiers that rank the geocoder's matches.
    public static IReadOnlyList<PlaceQuery> Parse(string? raw)
    {
        var text = string.Join(' ', (raw ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (text.Length > MaxLength) text = text[..MaxLength];
        if (Key(text).Length == 0) return [];

        var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(p => Key(p).Length > 0).ToList();
        var city = parts[0].Trim(' ', '.');
        var qualifiers = parts.Skip(1).Select(Key).ToList();

        if (Nicknames.TryGetValue(Key(text), out var whole)) return [new PlaceQuery(whole.City, [whole.Region])];
        if (Nicknames.TryGetValue(Key(city), out var nick)) return [new PlaceQuery(nick.City, qualifiers.Count > 0 ? qualifiers : [nick.Region])];
        if (qualifiers.Count > 0) return [new PlaceQuery(city, qualifiers)];

        // No comma: "Portland OR" and "Washington DC" end in a state code; "Paris France" might end in a country.
        var words = city.Split(' ');
        var last = Key(words[^1]).Replace(" ", "");
        if (words.Length >= 2 && last.Length == 2 && UsStates.ContainsKey(last))
            return [new PlaceQuery(string.Join(' ', words[..^1]), [last])];
        if (words.Length >= 3 && Key(string.Join(' ', words[^2..])) is var tail && tail.Replace(" ", "") == "dc")
            return [new PlaceQuery(string.Join(' ', words[..^2]), ["dc"])];

        var attempts = new List<PlaceQuery> { new(city, []) };
        for (var n = 1; n <= Math.Min(2, words.Length - 1); n++)
            attempts.Add(new PlaceQuery(string.Join(' ', words[..^n]), [Key(string.Join(' ', words[^n..]))]));
        return attempts;
    }

    public static bool Matches(PlaceCandidate c, string qualifier)
    {
        var region = Key(c.Region);
        var country = Key(c.Country);
        var code = (c.CountryCode ?? "").ToLowerInvariant();
        if (UsStates.TryGetValue(qualifier, out var state) && code == "us" && region == state) return true;
        if (CountryAliases.TryGetValue(qualifier, out var alias) && code == alias) return true;
        if (qualifier == code || qualifier == country) return true;
        // "Ile-de-France Region" and "Saint Ann Parish" match without their suffix.
        return region.Length > 0 && (region == qualifier || region.StartsWith(qualifier + " ", StringComparison.Ordinal));
    }

    // Matches for every qualifier come first (and alone when there are any), then names that match what was typed,
    // capitals and bigger places.
    public static IReadOnlyList<PlaceCandidate> Rank(IEnumerable<PlaceCandidate> candidates, PlaceQuery query)
    {
        var cityKey = Key(query.City);
        var list = candidates
            .GroupBy(c => (Key(c.Name), Key(c.Region), (c.CountryCode ?? "").ToUpperInvariant()))
            .Select(g => g.First())
            .Select((c, i) => (c, i, all: query.Qualifiers.Count > 0 && query.Qualifiers.All(q => Matches(c, q))))
            .ToList();
        if (list.Any(x => x.all)) list = list.Where(x => x.all).ToList();
        return list
            .OrderByDescending(x => Score(x.c, cityKey))
            .ThenBy(x => x.i)
            .Select(x => x.c)
            .Take(MaxResults)
            .ToList();
    }

    private static double Score(PlaceCandidate c, string cityKey)
    {
        var name = Key(c.Name);
        var score = name == cityKey ? 50 : name.StartsWith(cityKey, StringComparison.Ordinal) ? 30 : 0;
        score += c.FeatureCode switch { "PPLC" => 20, "PPLA" => 10, "PPLA2" or "PPLA3" or "PPLA4" => 5, _ => 0 };
        return score + (c.Population is > 0 and var p ? Math.Log10(p) * 10 : 0);
    }

    public static bool ValidCoordinates(double? lat, double? lon) =>
        lat is { } a && lon is { } o && double.IsFinite(a) && double.IsFinite(o) && a is >= -90 and <= 90 && o is >= -180 and <= 180;
}

// Recent searches are kept for a while, so typing, picking and saving the same place costs one geocoder call.
public sealed class PlaceCache
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(30);
    private const int Capacity = 500;
    private readonly ConcurrentDictionary<string, (DateTimeOffset At, IReadOnlyList<PlaceCandidate> Results)> entries = new();

    public bool TryGet(string key, out IReadOnlyList<PlaceCandidate> results)
    {
        if (entries.TryGetValue(key, out var hit) && DateTimeOffset.UtcNow - hit.At < Lifetime)
        {
            results = hit.Results;
            return true;
        }
        results = [];
        return false;
    }

    public void Set(string key, IReadOnlyList<PlaceCandidate> results)
    {
        if (entries.Count >= Capacity) entries.Clear();
        entries[key] = (DateTimeOffset.UtcNow, results);
    }
}

public sealed class PlaceSearch(IHttpClientFactory http, ILogger<PlaceSearch> logger, PlaceCache? cache = null)
{
    private readonly PlaceCache cache = cache ?? new PlaceCache();

    public async Task<IReadOnlyList<PlaceCandidate>> SearchAsync(string? text, CancellationToken ct = default)
    {
        var attempts = PlaceQueries.Parse(text);
        if (attempts.Count == 0 || PlaceQueries.Key(text).Length < 2) return [];
        // Keyed on the parsed query, so "Washington DC" and "washington, d.c." share one lookup.
        var key = PlaceQueries.Key(attempts[0].City) + "|" + string.Join("|", attempts[0].Qualifiers);
        if (cache.TryGet(key, out var cached)) return cached;

        IReadOnlyList<PlaceCandidate> results = [];
        foreach (var attempt in attempts)
        {
            if (PlaceQueries.Key(attempt.City).Length < 2) continue;
            results = PlaceQueries.Rank(await LookupAsync(attempt.City, ct), attempt);
            // A guessed split ("Paris France") only counts when the qualifier actually matched something.
            if (results.Count > 0 && (attempt == attempts[0] || attempt.Qualifiers.All(q => PlaceQueries.Matches(results[0], q)))) break;
            results = [];
        }
        cache.Set(key, results);
        return results;
    }

    // The best match, for text that wasn't picked from the list (older stored places, ChatGPT).
    public async Task<PlaceCandidate?> ResolveAsync(string? text, CancellationToken ct = default) =>
        (await SearchAsync(text, ct)).FirstOrDefault();

    private async Task<List<PlaceCandidate>> LookupAsync(string city, CancellationToken ct)
    {
        try
        {
            var client = http.CreateClient("weather");
            using var doc = JsonDocument.Parse(await client.GetStringAsync(
                $"https://geocoding-api.open-meteo.com/v1/search?count=20&language=en&format=json&name={Uri.EscapeDataString(city.Trim())}", ct));
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.ValueKind != JsonValueKind.Array) return [];
            var list = new List<PlaceCandidate>();
            foreach (var r in results.EnumerateArray())
            {
                if (r.Str("name") is not { Length: > 0 } name) continue;
                if (!r.TryGetProperty("latitude", out var lat) || !r.TryGetProperty("longitude", out var lon)) continue;
                list.Add(new PlaceCandidate(name, r.Str("admin1"), r.Str("country"), r.Str("country_code"), lat.GetDouble(), lon.GetDouble(), r.Str("timezone"),
                    r.TryGetProperty("population", out var pop) && pop.ValueKind == JsonValueKind.Number ? pop.GetInt64() : null, r.Str("feature_code")));
            }
            return list;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Place search failed: {Message}", ex.Message);
            throw new ServiceException("Place search isn't available right now. Try again in a minute.", 503);
        }
    }
}

public static class PlaceEndpoints
{
    public static void MapPlaceEndpoints(this WebApplication app)
    {
        app.MapGet("/api/places", async (string? q, PlaceSearch places, CancellationToken ct) =>
        {
            if ((q ?? "").Length > PlaceQueries.MaxLength) return Errors.Bad($"Keep it under {PlaceQueries.MaxLength} characters.");
            var results = await places.SearchAsync(q, ct);
            return Results.Ok(results.Select(p => new
            {
                p.Name, p.Region, p.Country, p.CountryCode, p.Latitude, p.Longitude, p.TimeZone, p.Label,
            }));
        }).RequireAuthorization(Auth.Policy);
    }
}
