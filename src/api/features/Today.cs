using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record Place(string Label, double Latitude, double Longitude, string? TimeZone);

// Open-Meteo is free and keyless. When it's unavailable, Cloakroom says which seasonal assumption it used instead.
public sealed class WeatherService(IHttpClientFactory http, CloakroomDb db, CurrentAccount current, ILogger<WeatherService> logger, PlaceSearch? places = null)
{
    private readonly PlaceSearch places = places ?? new PlaceSearch(http, Microsoft.Extensions.Logging.Abstractions.NullLogger<PlaceSearch>.Instance);

    // Free text goes through the same search as the place picker, so "Washington DC" finds Washington, D.C.
    public async Task<Place?> GeocodeAsync(string city) =>
        await places.ResolveAsync(city) is { } p ? new Place(p.Label, p.Latitude, p.Longitude, p.TimeZone) : null;

    // The IANA zone at a point, for stops saved before zones were stored. Null when the lookup fails; the caller tries again another time.
    public async Task<string?> TimeZoneAtAsync(double lat, double lon, CancellationToken ct = default)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var client = http.CreateClient("weather");
            using var doc = JsonDocument.Parse(await client.GetStringAsync(
                FormattableString.Invariant($"https://api.open-meteo.com/v1/forecast?latitude={lat}&longitude={lon}&timezone=auto&forecast_days=1"), timeout.Token));
            return doc.RootElement.Str("timezone") is { Length: > 0 } zone ? zone : null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("Time zone lookup failed: {Message}", ex.Message);
            return null;
        }
    }

    public async Task<(WeatherContext Context, string? City, DateOnly LocalDate)> TodayAsync()
    {
        var (context, city, date, _) = await HereAsync();
        return (context, city, date);
    }

    // While traveling, dress for where you are, not for home. If the stop can't be looked up, say so rather than use home weather.
    public async Task<(WeatherContext Context, string? City, DateOnly LocalDate, double? Latitude)> HereAsync()
    {
        var account = await db.Accounts.AsNoTracking().FirstAsync(a => a.Id == current.Id);
        var localDate = LocalDate(account.TimeZone);

        if (await TripTodayAsync(localDate) is { } here)
        {
            var stop = here.Stop;
            localDate = here.Date;
            if (stop.Latitude is null)
            {
                try
                {
                    if (await GeocodeAsync(stop.Place) is { } place) (stop.Label, stop.Latitude, stop.Longitude, stop.TimeZone) = (place.Label, place.Latitude, place.Longitude, place.TimeZone);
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

    // The season where the person is today, without a weather call: the trip stop's latitude while traveling, else home.
    public async Task<string> SeasonNowAsync()
    {
        var account = await db.Accounts.AsNoTracking().FirstAsync(a => a.Id == current.Id);
        var localDate = LocalDate(account.TimeZone);
        var here = await TripTodayAsync(localDate);
        return here is { Stop.Latitude: { } stopLat } ? SeasonOf(here.Value.Date, stopLat) : SeasonOf(localDate, account.Latitude);
    }

    private async Task<(Trip Trip, TripStop Stop, DateOnly Date)?> TripTodayAsync(DateOnly homeDate)
    {
        var trips = await db.Trips.AsNoTracking().Where(t => t.StartDate <= homeDate.AddDays(1) && t.EndDate >= homeDate.AddDays(-1))
            .OrderBy(t => t.StartDate).ToListAsync();
        return TripToday(trips, DateTimeOffset.UtcNow, homeDate);
    }

    // Which trip day it is right now, judged by the clock where the traveller is rather than at home: on the first
    // morning in Tokyo it can still be the previous evening in London. That's the stop's own time zone from the
    // geocoder. Stops saved before zones were stored fall back to their longitude (15° to the hour) until the trip is
    // next opened, and a stop that hasn't been looked up at all goes by the home date.
    internal static (Trip Trip, TripStop Stop, DateOnly Date)? TripToday(IEnumerable<Trip> trips, DateTimeOffset utcNow, DateOnly homeDate)
    {
        foreach (var trip in trips.OrderBy(t => t.StartDate))
        {
            for (var date = homeDate.AddDays(1); date >= homeDate.AddDays(-1); date = date.AddDays(-1))
            {
                if (date < trip.StartDate || date > trip.EndDate) continue;
                if (StopFor(trip, date.DayNumber - trip.StartDate.DayNumber + 1) is not { } stop) continue;
                var there = StopDate(stop, utcNow) ?? homeDate;
                if (there == date) return (trip, stop, date);
            }
        }
        return null;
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

    internal static DateOnly? StopDate(TripStop stop, DateTimeOffset utcNow)
    {
        if (stop.TimeZone is { Length: > 0 } zone && TimeZoneInfo.TryFindSystemTimeZoneById(zone, out var tz))
            return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(utcNow, tz).DateTime);
        return stop.Longitude is { } lon ? DateOnly.FromDateTime(utcNow.UtcDateTime.AddHours(Math.Round(lon / 15))) : null;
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

    // Every Today load asks for the same forecast, and Open-Meteo's round trip was most of that page's time. A forecast
    // doesn't change much in half an hour, so answers are kept that long per place (to about a kilometer) and dates.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (DateTime At, List<WeatherContext> Days)> forecasts = new();
    private static readonly TimeSpan ForecastFresh = TimeSpan.FromMinutes(30);

    public async Task<List<WeatherContext>> ForecastAsync(double lat, double lon, DateOnly start, DateOnly end)
    {
        // Open-Meteo forecasts reach 16 days out. Beyond that the caller falls back to seasonal expectations.
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (start > today.AddDays(15)) return [];
        if (end > today.AddDays(15)) end = today.AddDays(15);
        var key = FormattableString.Invariant($"{lat:F2},{lon:F2},{start:yyyy-MM-dd},{end:yyyy-MM-dd}");
        if (forecasts.TryGetValue(key, out var kept) && DateTime.UtcNow - kept.At < ForecastFresh) return [.. kept.Days];
        var days = await FetchForecastAsync(lat, lon, start, end);
        if (days.Count > 0)
        {
            if (forecasts.Count > 1000) forecasts.Clear();
            forecasts[key] = (DateTime.UtcNow, days);
        }
        return [.. days];
    }

    private async Task<List<WeatherContext>> FetchForecastAsync(double lat, double lon, DateOnly start, DateOnly end)
    {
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
                var sky = Describe(code);
                var date = DateOnly.Parse(daily.GetProperty("time")[i].GetString()!, System.Globalization.CultureInfo.InvariantCulture);
                list.Add(new WeatherContext(high, low, rain, wind,
                    $"{sky}, {WeatherContext.Fahrenheit(low)}–{WeatherContext.Fahrenheit(high)}°F" + (rain >= 0.3 ? $", {WeatherContext.Degrees(rain * 100)}% chance of {PrecipWord(sky, high, low)}" : ""),
                    true, "Forecast from Open-Meteo.", SeasonOf(date, lat)));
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
        return month switch { 12 or 1 or 2 => "winter", 3 or 4 or 5 => "spring", 6 or 7 or 8 => "summer", _ => "fall" };
    }

    // Typical weather without a lookup. With a latitude it's a rough climate curve: warmer toward the equator, a wider
    // swing between seasons further from it, and coldest in mid-January north of the equator or mid-July south of it.
    public static WeatherContext Seasonal(DateOnly date, double? latitude, string why)
    {
        var label = SeasonOf(date, latitude);
        double high, low;
        if (latitude is { } lat)
        {
            var abs = Math.Abs(lat);
            var mean = 29 - 0.4 * abs;
            var swing = Math.Min(0.22 * abs, 16);
            var coldest = lat >= 0 ? 15 : 196;
            var day = (date.DayOfYear - coldest + 365) % 365;
            var temp = mean - swing * Math.Cos(2 * Math.PI * day / 365.0);
            (high, low) = (Math.Round(temp + 4), Math.Round(temp - 4));
        }
        else
        {
            (high, low) = label switch
            {
                "winter" => (5.0, -2.0),
                "spring" => (15.0, 6.0),
                "summer" => (27.0, 17.0),
                _ => (16.0, 8.0),
            };
        }
        return Typical(date, latitude, high, low, 0.3, why);
    }

    private static WeatherContext Typical(DateOnly date, double? latitude, double high, double low, double precip, string why)
    {
        var label = SeasonOf(date, latitude);
        var (h, l) = (WeatherContext.Fahrenheit(high), WeatherContext.Fahrenheit(low));
        var wet = precip >= 0.3 ? $", {WeatherContext.Degrees(precip * 100)}% chance of {PrecipWord(null, high, low)}" : "";
        return new WeatherContext(high, low, precip, 15, $"Typical {label} weather, about {l}–{h}°F{wet}", false, why, label);
    }

    // Typical weather for each date from the same dates a year earlier at this place, smoothed over two weeks either
    // side. One call covers a whole stop. Null when the archive isn't available, so the caller can fall back.
    public async Task<Dictionary<DateOnly, WeatherContext>?> ClimateAsync(double lat, double lon, DateOnly start, DateOnly end, string why)
    {
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        // The archive runs a few days behind, so go back as many whole years as it takes to be fully in the past.
        var years = 1;
        while (end.AddYears(-years).AddDays(14) > today.AddDays(-7)) years++;
        var from = start.AddYears(-years).AddDays(-14);
        var to = end.AddYears(-years).AddDays(14);
        try
        {
            var client = http.CreateClient("weather");
            var url = FormattableString.Invariant(
                $"https://archive-api.open-meteo.com/v1/archive?latitude={lat}&longitude={lon}&daily=temperature_2m_max,temperature_2m_min,precipitation_sum&timezone=auto&start_date={from:yyyy-MM-dd}&end_date={to:yyyy-MM-dd}");
            using var doc = JsonDocument.Parse(await client.GetStringAsync(url));
            var daily = doc.RootElement.GetProperty("daily");
            var rows = new List<(DateOnly Date, double High, double Low, bool Wet)>();
            for (var i = 0; i < daily.GetProperty("time").GetArrayLength(); i++)
            {
                if (daily.GetProperty("temperature_2m_max")[i].ValueKind != JsonValueKind.Number || daily.GetProperty("temperature_2m_min")[i].ValueKind != JsonValueKind.Number) continue;
                var precip = daily.GetProperty("precipitation_sum")[i];
                rows.Add((DateOnly.Parse(daily.GetProperty("time")[i].GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                    daily.GetProperty("temperature_2m_max")[i].GetDouble(), daily.GetProperty("temperature_2m_min")[i].GetDouble(),
                    precip.ValueKind == JsonValueKind.Number && precip.GetDouble() >= 1));
            }
            return Smooth(rows, start, end, years, lat, why);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Climate lookup failed: {Message}", ex.Message);
            return null;
        }
    }

    internal static Dictionary<DateOnly, WeatherContext>? Smooth(
        IReadOnlyList<(DateOnly Date, double High, double Low, bool Wet)> rows, DateOnly start, DateOnly end, int years, double lat, string why)
    {
        var result = new Dictionary<DateOnly, WeatherContext>();
        for (var date = start; date <= end; date = date.AddDays(1))
        {
            var center = date.AddYears(-years);
            var window = rows.Where(r => Math.Abs(r.Date.DayNumber - center.DayNumber) <= 14).ToList();
            if (window.Count < 7) return null;
            result[date] = Typical(date, lat, window.Average(r => r.High), window.Average(r => r.Low), Math.Round(window.Count(r => r.Wet) / (double)window.Count, 2), why);
        }
        return result;
    }

    // What falls: snow when the sky or the temperature says so, rain when it says that, and "rain or snow" around freezing.
    public static string PrecipWord(string? summary, double high, double low)
    {
        var sky = summary?.Split(',')[0].Trim().ToLowerInvariant() ?? "";
        if (sky.StartsWith("snow")) return "snow";
        if (sky is "rain" or "drizzle" or "showers" or "thunderstorms") return high <= 1 ? "snow" : "rain";
        if (high <= 1) return "snow";
        return low <= 1 ? "rain or snow" : "rain";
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
        // Pieces, not jobs, and the same ones Review lists with a Retry button.
        var failed = (await GarmentService.FailedPhotoGarmentsAsync(db)).Count;
        var upcomingTrip = await db.Trips.AsNoTracking().Where(t => t.StartDate > date && t.StartDate <= date.AddDays(14)).OrderBy(t => t.StartDate).FirstOrDefaultAsync();
        var noPhoto = await db.Garments.Where(g => g.Status == GarmentStatus.Active && g.DisplayAssetId == null).Select(g => g.Id).Take(2).ToListAsync();

        var actions = new List<object>();
        if (questions > 0) actions.Add(new { kind = "question", text = questions == 1 ? "1 garment has a question for you" : $"{questions} garments have questions for you", link = "#/review" });
        if (drafts - questions > 0) actions.Add(new { kind = "review", text = drafts - questions == 1 ? "1 photo is waiting for review" : $"{drafts - questions} photos are waiting for review", link = "#/review" });
        if (failed > 0) actions.Add(new { kind = "retry", text = failed == 1 ? "1 photo couldn't be processed" : $"{failed} photos couldn't be processed", link = "#/review" });
        if (activeTrip is not null)
            actions.Insert(0, new { kind = "trip", text = $"Today's plan for {activeTrip.Name}" + (tripDay is not null ? $" in {tripDay.Place}" : ""), link = $"#/trips/{activeTrip.Id}" });
        if (upcomingTrip is not null)
        {
            var unpacked = upcomingTrip.Entries.Count(e => TripService.Packable(e) && !e.Packed);
            var starts = upcomingTrip.StartDate.ToString("MMM d", System.Globalization.CultureInfo.GetCultureInfo("en-US"));
            actions.Add(new { kind = "trip", text = unpacked > 0 ? $"{unpacked} left to pack for {upcomingTrip.Name}, {starts}" : $"{upcomingTrip.Name} starts {starts}", link = $"#/trips/{upcomingTrip.Id}" });
        }
        // One piece opens itself, where a photo can be added. Several are listed in Review.
        if (noPhoto.Count > 0)
        {
            var missing = noPhoto.Count == 1 ? 1 : await db.Garments.CountAsync(g => g.Status == GarmentStatus.Active && g.DisplayAssetId == null);
            actions.Add(new { kind = "photo", text = missing == 1 ? "1 garment needs a photo" : $"{missing} garments need a photo",
                link = missing == 1 ? $"#/wardrobe/{noPhoto[0]}" : "#/review" });
        }
        var unmeasured = (await db.Garments.AsNoTracking().Where(g => g.Status == GarmentStatus.Active).ToListAsync()).Count(GarmentMeasures.Missing);
        if (unmeasured > 0)
            actions.Add(new { kind = "measurements", text = unmeasured == 1 ? "1 garment is missing measurements" : $"{unmeasured} garments are missing measurements",
                link = "#/wardrobe?missing=measurements" });
        var measurements = (await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync())?.Measurements;
        if (TryOnBody.From(measurements)?.Height is null)
            actions.Add(new { kind = "height", text = "Add your height for try-on previews", link = "#/sizes" });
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

    internal static string DefaultOccasion(DateOnly date, WeatherContext weather) =>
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
                // A suit covers the pants for dressier occasions.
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
                    $"No {(covering.Length > 1 ? "pants, skirt or suit" : SlotLabel(slot))} suited to {occasion.Label.ToLowerInvariant()}",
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
                ? "Add a search provider in Settings to get purchase links."
                : $"Add {12 - wardrobe.Count} more garments before Cloakroom suggests purchases.",
        };
    }

    private static string FormalityHint(Occasions.Profile o) => o.MinFormality switch
    {
        >= 3 => "Look for something business or formal.",
        2 => "Smart casual works well here.",
        _ => "Something casual and easy.",
    };

    private static string SlotLabel(string slot) => slot switch { "top" => "top", "bottom" => "pants or skirt", "shoes" => "shoes", _ => slot };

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
