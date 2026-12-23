using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record Place(string Label, double Latitude, double Longitude, string? TimeZone);

// Open-Meteo is free and keyless. When it's unavailable, Cloakroom says which seasonal assumption it used instead.
public sealed class WeatherService(IHttpClientFactory http, CloakroomDb db, CurrentAccount current, ILogger<WeatherService> logger)
{
    public async Task<Place?> GeocodeAsync(string city)
    {
        try
        {
            var client = http.CreateClient("weather");
            using var doc = JsonDocument.Parse(await client.GetStringAsync(
                $"https://geocoding-api.open-meteo.com/v1/search?count=1&language=en&format=json&name={Uri.EscapeDataString(city.Trim())}"));
            if (!doc.RootElement.TryGetProperty("results", out var results) || results.GetArrayLength() == 0) return null;
            var r = results[0];
            var label = string.Join(", ", new[] { r.Str("name"), r.Str("admin1"), r.Str("country_code") }.Where(s => !string.IsNullOrEmpty(s)));
            return new Place(label, r.GetProperty("latitude").GetDouble(), r.GetProperty("longitude").GetDouble(), r.Str("timezone"));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Geocoding failed: {Message}", ex.Message);
            throw new ServiceException("The city lookup isn't available right now. Try again later.", 503);
        }
    }

    public async Task<(WeatherContext Context, string? City, DateOnly LocalDate)> TodayAsync()
    {
        var (context, city, date, _) = await HereAsync();
        return (context, city, date);
    }

    // While travelling, dress for where you are, not for home. If the stop can't be looked up, say so rather than use home weather.
    public async Task<(WeatherContext Context, string? City, DateOnly LocalDate, double? Latitude)> HereAsync()
    {
        var account = await db.Accounts.AsNoTracking().FirstAsync(a => a.Id == current.Id);
        var localDate = LocalDate(account.TimeZone);

        var trip = await db.Trips.AsNoTracking().Where(t => t.StartDate <= localDate && t.EndDate >= localDate).OrderBy(t => t.StartDate).FirstOrDefaultAsync();
        if (trip is not null && StopFor(trip, localDate.DayNumber - trip.StartDate.DayNumber + 1) is { } stop)
        {
            if (stop.Latitude is null)
            {
                try
                {
                    if (await GeocodeAsync(stop.Place) is { } place) (stop.Label, stop.Latitude, stop.Longitude) = (place.Label, place.Latitude, place.Longitude);
                }
                catch (ServiceException) { }
            }
            if (stop.Latitude is not { } lat || stop.Longitude is not { } lon)
                return (Seasonal(localDate, null, $"Couldn't look up {stop.Place}, so this uses typical weather for the season."), stop.Place, localDate, null);
            var forecast = await ForecastAsync(lat, lon, localDate, localDate);
            return (forecast.FirstOrDefault() ?? Seasonal(localDate, lat, $"The forecast for {stop.Place} isn't available, so this uses typical weather for the season."), stop.Label ?? stop.Place, localDate, lat);
        }

        if (account.Latitude is null || account.Longitude is null)
        {
            return (Seasonal(localDate, null, "No city set, so this uses typical weather for the season."), null, localDate, null);
        }
        var days = await ForecastAsync(account.Latitude.Value, account.Longitude.Value, localDate, localDate);
        return (days.FirstOrDefault() ?? Seasonal(localDate, account.Latitude, "The forecast isn't available, so this uses typical weather for the season."), account.City, localDate, account.Latitude);
    }

    // A trip planned with only a destination still counts as one stop.
    internal static TripStop? StopFor(Trip trip, int dayNumber)
    {
        var reached = 0;
        foreach (var stop in trip.Stops)
        {
            reached += stop.Days;
            if (dayNumber <= reached) return stop;
        }
        return trip.Stops.LastOrDefault() ?? (string.IsNullOrWhiteSpace(trip.Destination) ? null : new TripStop { Place = trip.Destination });
    }

    public static DateOnly LocalDate(string? timeZone)
    {
        try
        {
            var tz = timeZone is null ? TimeZoneInfo.Utc : TimeZoneInfo.FindSystemTimeZoneById(timeZone);
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, tz).DateTime);
        }
        catch (TimeZoneNotFoundException)
        {
            return DateOnly.FromDateTime(DateTime.UtcNow);
        }
    }

    public async Task<List<WeatherContext>> ForecastAsync(double lat, double lon, DateOnly start, DateOnly end)
    {
        // Open-Meteo forecasts reach 16 days out. Beyond that the caller falls back to seasonal expectations.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (start > today.AddDays(15)) return [];
        if (end > today.AddDays(15)) end = today.AddDays(15);
        try
        {
            var client = http.CreateClient("weather");
            var url = FormattableString.Invariant(
                $"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&daily=temperature_2m_max,temperature_2m_min,precipitation_probability_max,wind_speed_10m_max,weather_code&timezone=auto&start_date={start:yyyy-MM-dd}&end_date={end:yyyy-MM-dd}");
            using var doc = JsonDocument.Parse(await client.GetStringAsync(url));
            var daily = doc.RootElement.GetProperty("daily");
            var list = new List<WeatherContext>();
            for (var i = 0; i < daily.GetProperty("time").GetArrayLength(); i++)
            {
                var high = daily.GetProperty("temperature_2m_max")[i].GetDouble();
                var low = daily.GetProperty("temperature_2m_min")[i].GetDouble();
                var rain = daily.GetProperty("precipitation_probability_max")[i].ValueKind == JsonValueKind.Number ? daily.GetProperty("precipitation_probability_max")[i].GetDouble() / 100 : 0;
                var wind = daily.GetProperty("wind_speed_10m_max")[i].GetDouble();
                var code = daily.GetProperty("weather_code")[i].GetInt32();
                list.Add(new WeatherContext(high, low, rain, wind, $"{Describe(code)}, {(int)Math.Round(low)}–{(int)Math.Round(high)}°C" + (rain >= 0.3 ? $", {Math.Round(rain * 100)}% chance of rain" : ""), true, "Forecast from Open-Meteo."));
            }
            return list;
        }
        catch (Exception ex)
        {
            logger.LogWarning("Forecast failed: {Message}", ex.Message);
            return [];
        }
    }

    public static string SeasonOf(DateOnly date, double? latitude)
    {
        var month = date.Month;
        if (latitude < 0) month = (month + 5) % 12 + 1;
        return month switch { 12 or 1 or 2 => "winter", 3 or 4 or 5 => "spring", 6 or 7 or 8 => "summer", _ => "autumn" };
    }

    public static WeatherContext Seasonal(DateOnly date, double? latitude, string why)
    {
        var label = SeasonOf(date, latitude);
        var (high, low) = label switch
        {
            "winter" => (5.0, -2.0),
            "spring" => (15.0, 6.0),
            "summer" => (27.0, 17.0),
            _ => (16.0, 8.0),
        };
        return new WeatherContext(high, low, 0.3, 15, $"Typical {label} weather, about {low}–{high}°C", false, why);
    }

    private static string Describe(int code) => code switch
    {
        0 => "Clear",
        1 or 2 => "Partly cloudy",
        3 => "Overcast",
        45 or 48 => "Fog",
        >= 51 and <= 57 => "Drizzle",
        >= 61 and <= 67 => "Rain",
        >= 71 and <= 77 => "Snow",
        >= 80 and <= 82 => "Showers",
        85 or 86 => "Snow showers",
        >= 95 => "Thunderstorms",
        _ => "Mixed",
    };
}

internal static class JsonExtensions
{
    public static string? Str(this JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}

public sealed class TodayService(CloakroomDb db, CurrentAccount current, WeatherService weather, OutfitService outfits)
{
    public async Task<object> TodayAsync(string? occasion, int seed)
    {
        var (context, city, date, latitude) = await weather.HereAsync();
        var activeTrip = await db.Trips.AsNoTracking().Where(t => t.StartDate <= date && t.EndDate >= date).OrderBy(t => t.StartDate).FirstOrDefaultAsync();
        var tripDay = activeTrip?.Days.FirstOrDefault(d => d.Date == date);
        occasion ??= DefaultOccasion(date, context);
        var (wardrobe, profile, history, dismissed) = await outfits.ContextAsync();
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest(occasion, context, [], seed, 1), profile, history, dismissed);

        var drafts = await db.Garments.CountAsync(g => g.Status == GarmentStatus.Draft);
        var questions = await db.Garments.CountAsync(g => g.Status == GarmentStatus.Draft && g.PendingQuestion != null);
        var failed = await db.Jobs.CountAsync(j => j.Status == JobStatus.Failed && j.GarmentId != null && GarmentService.PhotoJobKinds.Contains(j.Kind));
        var upcomingTrip = await db.Trips.AsNoTracking().Where(t => t.StartDate > date && t.StartDate <= date.AddDays(14)).OrderBy(t => t.StartDate).FirstOrDefaultAsync();
        var noPhoto = await db.Garments.CountAsync(g => g.Status == GarmentStatus.Active && g.DisplayAssetId == null);

        var actions = new List<object>();
        if (questions > 0) actions.Add(new { kind = "question", text = questions == 1 ? "1 garment has a question for you" : $"{questions} garments have questions for you", link = "#/review" });
        if (drafts - questions > 0) actions.Add(new { kind = "review", text = drafts - questions == 1 ? "1 photo is waiting for review" : $"{drafts - questions} photos are waiting for review", link = "#/review" });
        if (failed > 0) actions.Add(new { kind = "retry", text = failed == 1 ? "1 photo couldn't be processed" : $"{failed} photos couldn't be processed", link = "#/review" });
        if (activeTrip is not null)
            actions.Insert(0, new { kind = "trip", text = $"Today's plan for {activeTrip.Name}" + (tripDay is not null ? $" in {tripDay.Place}" : ""), link = $"#/trips/{activeTrip.Id}" });
        if (upcomingTrip is not null)
        {
            var unpacked = upcomingTrip.Entries.Count(e => TripService.Packable(e) && !e.Packed);
            actions.Add(new { kind = "trip", text = $"{upcomingTrip.Name} starts {upcomingTrip.StartDate:MMM d}" + (unpacked > 0 ? $" · {unpacked} to pack" : ""), link = $"#/trips/{upcomingTrip.Id}" });
        }
        if (noPhoto > 0) actions.Add(new { kind = "photo", text = noPhoto == 1 ? "1 garment needs a photo" : $"{noPhoto} garments need a photo", link = "#/wardrobe" });
        if (city is null) actions.Add(new { kind = "city", text = "Set your city for weather-aware outfits", link = "#/settings" });

        return new
        {
            date,
            city,
            travelling = activeTrip is not null,
            season = WeatherService.SeasonOf(date, latitude),
            weather = context,
            occasion = Occasions.Get(occasion).Key,
            occasionLabel = Occasions.Get(occasion).Label,
            look = looks.FirstOrDefault() is { } look ? outfits.LookView(look, wardrobe) : null,
            wardrobeSize = wardrobe.Count,
            actions,
        };
    }

    private static string DefaultOccasion(DateOnly date, WeatherContext weather) =>
        weather.TempHighC < 4 ? "winter-day" : date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "casual" : "work";

    public async Task<object> GapsAsync()
    {
        var (wardrobe, _, _, _) = await outfits.ContextAsync();
        var saved = await db.Outfits.AsNoTracking().ToListAsync();
        var decisions = await db.GapDecisions.AsNoTracking().ToDictionaryAsync(d => d.Key, d => d.Decision);
        var bySlot = wardrobe.GroupBy(g => Slots.ForCategory(g.Category)).ToDictionary(g => g.Key, g => g.ToList());
        var gaps = new List<Gap>();

        // Occasions the person actually dresses for: their saved looks plus everyday defaults.
        var occasions = saved.Select(o => o.Occasion).OfType<string>()
            .Concat(wardrobe.SelectMany(g => g.Occasions))
            .Concat(["work", "casual", "dinner-party", "winter-day"])
            .Select(o => Occasions.Get(o)).DistinctBy(o => o.Key).ToList();

        foreach (var occasion in occasions)
        {
            foreach (var slot in Slots.Core)
            {
                // A suit covers the trousers for dressier occasions.
                string[] covering = slot == "bottom" && occasion.MinFormality >= 3 ? ["bottom", "suit"] : [slot];
                var fits = covering.SelectMany(s => bySlot.GetValueOrDefault(s, [])).Where(g =>
                {
                    var f = Occasions.Formality(g.Formality);
                    return g.Occasions.Contains(occasion.Key) || (f >= occasion.MinFormality && f <= occasion.MaxFormality);
                }).ToList();
                if (fits.Count > 0) continue;

                // A gap matters more when it blocks saved looks.
                var blocked = saved.Count(o => o.Occasion == occasion.Key && !o.Items.Any(i => covering.Contains(i.Slot)));
                gaps.Add(new Gap($"{occasion.Key}:{slot}", slot, occasion.Key,
                    $"No {(covering.Length > 1 ? "trousers, skirt or suit" : SlotLabel(slot))} suited to {occasion.Label.ToLowerInvariant()}",
                    blocked > 0 ? $"{blocked} saved {occasion.Label.ToLowerInvariant()} look{(blocked == 1 ? "" : "s")} can't be completed without one." : FormalityHint(occasion),
                    blocked * 3 + (occasion.Key is "work" or "casual" ? 2 : 1)));
            }
        }

        if (!bySlot.ContainsKey("outerwear"))
            gaps.Add(new Gap("any:outerwear", "outerwear", "winter-day", "No outerwear", "Cold or wet days have nothing to go on top.", 4));

        var shoes = bySlot.GetValueOrDefault("shoes", []);
        if (shoes.Count > 0 && !shoes.Any(s => $"{s.Name} {s.Fabric}".Contains("leather", StringComparison.OrdinalIgnoreCase) || $"{s.Name}".Contains("boot", StringComparison.OrdinalIgnoreCase)))
            gaps.Add(new Gap("weather:shoes", "shoes", "winter-day", "No shoes that handle rain", "Every pair you own looks like canvas or suede.", 2));

        var enoughCoverage = wardrobe.Count >= 12;
        return new
        {
            gaps = gaps.Where(g => decisions.GetValueOrDefault(g.Key) is null or "keep-looking")
                .OrderByDescending(g => g.Priority)
                .Select(g => new { g.Key, g.Slot, g.Occasion, g.Title, g.Detail, decision = decisions.GetValueOrDefault(g.Key) }),
            resolved = decisions.Where(d => d.Value is "own-it" or "skip").Select(d => new { key = d.Key, decision = d.Value }),
            purchaseRecommendations = enoughCoverage
                ? "Add a search provider in Settings to get purchase links. Until then, gaps show what to look for."
                : $"Add {12 - wardrobe.Count} more garments before Cloakroom suggests purchases.",
        };
    }

    private static string FormalityHint(Occasions.Profile o) => o.MinFormality switch
    {
        >= 3 => "Look for something business or formal.",
        2 => "Smart casual works well here.",
        _ => "Something casual and easy.",
    };

    private static string SlotLabel(string slot) => slot switch { "top" => "top", "bottom" => "trousers or skirt", "shoes" => "shoes", _ => slot };

    public async Task DecideGapAsync(string key, string decision)
    {
        if (decision is not ("own-it" or "keep-looking" or "skip")) throw new ServiceException("Choose own-it, keep-looking or skip.");
        var existing = await db.GapDecisions.FirstOrDefaultAsync(d => d.Key == key);
        if (existing is null) db.GapDecisions.Add(new GapDecision { OwnerId = current.Id, Key = key, Decision = decision });
        else { existing.Decision = decision; existing.UpdatedAt = DateTimeOffset.UtcNow; }
        await db.SaveChangesAsync();
    }

    private sealed record Gap(string Key, string Slot, string Occasion, string Title, string Detail, int Priority);
}

public static class TodayEndpoints
{
    public static void MapTodayEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        api.MapGet("/today", (string? occasion, int? seed, TodayService s) => s.TodayAsync(occasion, seed ?? 0));
        api.MapGet("/gaps", (TodayService s) => s.GapsAsync());
        api.MapPost("/gaps/decide", async (GapInput input, TodayService s) => { await s.DecideGapAsync(input.Key, input.Decision); return Results.NoContent(); });
    }

    public sealed record GapInput(string Key, string Decision);
}
