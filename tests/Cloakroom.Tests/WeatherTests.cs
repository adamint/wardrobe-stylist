using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cloakroom.Tests;

public class WeatherTests
{
    [Theory]
    [InlineData(2026, 1, 15, 47.6, "winter")]
    [InlineData(2026, 7, 15, 47.6, "summer")]
    [InlineData(2026, 1, 15, -33.9, "summer")]
    [InlineData(2026, 4, 20, -33.9, "fall")]
    [InlineData(2026, 4, 20, null, "spring")]
    public void Season_follows_the_hemisphere(int year, int month, int day, double? latitude, string expected) =>
        Assert.Equal(expected, WeatherService.SeasonOf(new DateOnly(year, month, day), latitude));

    [Fact]
    public void Seasonal_fallback_explains_itself()
    {
        var w = WeatherService.Seasonal(new DateOnly(2026, 1, 15), 47.6, "No city set.");

        Assert.False(w.IsForecast);
        Assert.Equal("No city set.", w.Assumption);
        Assert.True(w.TempHighC < 15);
    }

    [Fact]
    public void Typical_weather_depends_on_where_you_are()
    {
        var feb = new DateOnly(2027, 2, 10);
        var tokyo = WeatherService.Seasonal(feb, 35.7, "Typical.");
        var oslo = WeatherService.Seasonal(feb, 59.9, "Typical.");
        var sydneyJuly = WeatherService.Seasonal(new DateOnly(2027, 7, 10), -33.9, "Typical.");
        var sydneyJan = WeatherService.Seasonal(new DateOnly(2027, 1, 10), -33.9, "Typical.");
        var nowhere = WeatherService.Seasonal(feb, null, "Typical.");

        Assert.True(tokyo.TempHighC > oslo.TempHighC + 5);
        Assert.InRange(tokyo.TempHighC, 6, 16);
        Assert.True(sydneyJan.TempHighC > sydneyJuly.TempHighC + 5);
        Assert.Equal("winter", sydneyJuly.Season);
        Assert.Equal((5.0, -2.0), (nowhere.TempHighC, nowhere.TempLowC));
    }

    [Fact]
    public void Climate_averages_last_years_records_around_each_day()
    {
        var start = new DateOnly(2027, 2, 10);
        var rows = Enumerable.Range(-20, 45)
            .Select(i => (Date: start.AddYears(-1).AddDays(i), High: 10.0, Low: 2.0, Wet: i % 4 == 0))
            .ToList();

        var days = WeatherService.Smooth(rows, start, start.AddDays(2), 1, 35.7, "From records.");

        Assert.NotNull(days);
        Assert.Equal(3, days!.Count);
        var w = days[start];
        Assert.Equal((10.0, 2.0), (w.TempHighC, w.TempLowC));
        Assert.InRange(w.PrecipChance, 0.2, 0.32);
        Assert.False(w.IsForecast);
        Assert.Equal("winter", w.Season);
        Assert.Null(WeatherService.Smooth([], start, start, 1, 35.7, "From records."));
    }

    [Theory]
    [InlineData("Snow", 1, -4, "snow")]
    [InlineData("Snow showers", 3, -1, "snow")]
    [InlineData("Rain", 12, 6, "rain")]
    [InlineData("Overcast", 4, -1, "rain or snow")]
    [InlineData("Typical winter weather, about -8–-2°C", -2, -8, "snow")]
    public void Precipitation_matches_the_conditions(string summary, double high, double low, string expected) =>
        Assert.Equal(expected, WeatherService.PrecipWord(summary, high, low));

    [Fact]
    public void A_snowy_typical_day_never_mentions_rain()
    {
        var w = WeatherService.Seasonal(new DateOnly(2027, 1, 15), 64, "Typical.") with { PrecipChance = 0.6 };

        Assert.Equal("snow", w.PrecipWord);
        Assert.DoesNotContain("rain", WeatherService.Seasonal(new DateOnly(2027, 1, 15), 64, "Typical.").Summary);
    }

    [Fact]
    public void Trip_reasons_follow_the_day_when_its_forecast_changes()
    {
        var t = new Trip
        {
            Days = [new TripDay { Day = 1, High = 2.5 }, new TripDay { Day = 2, High = 26.4 }],
            Entries =
            [
                new TripEntry { Kind = "outfit", Day = 1, Reason = "Warm for a 40° high." },
                new TripEntry { Kind = "outfit", Day = 2, Reason = "Your trail shoes. Breathable for a 72° day." },
                new TripEntry { Kind = "outfit", Day = 1, Reason = "Keeps the rain off." },
            ],
        };

        TripService.RefreshReasons(t);

        Assert.Equal(["Warm for a 37° high.", "Your trail shoes. Breathable for a 80° day.", "Keeps the rain off."], t.Entries.Select(e => e.Reason));
    }
}

public class ForecastCacheTests
{
    [Fact]
    public async Task The_same_forecast_is_fetched_once_and_a_failed_one_isnt_kept()
    {
        using var store = new TestDb();
        await using var db = store.Open(Guid.NewGuid());
        var day = DateOnly.FromDateTime(DateTime.UtcNow);
        // Coordinates no other test uses, since kept forecasts outlive one WeatherService.
        var (lat, lon) = (-12.3456, 98.7654);
        var json = $$$"""{"daily":{"time":["{{{day:yyyy-MM-dd}}}"],"temperature_2m_max":[20.0],"temperature_2m_min":[10.0],"precipitation_probability_max":[10],"wind_speed_10m_max":[5.0],"weather_code":[1]}}""";
        var down = new FakeHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));
        var up = new FakeHandler(_ => FakeHandler.Text(json, "application/json"));
        WeatherService Weather(FakeHandler h) => new(new FakeHttpFactory(h), db, new CurrentAccount(), NullLogger<WeatherService>.Instance);

        Assert.Empty(await Weather(down).ForecastAsync(lat, lon, day, day));
        Assert.Single(await Weather(up).ForecastAsync(lat, lon, day, day));
        Assert.Single(await Weather(up).ForecastAsync(lat, lon, day, day));

        Assert.Single(down.Seen);
        Assert.Single(up.Seen);
    }
}

public class TimeZoneBackfillTests
{
    private static readonly Guid Me = Guid.NewGuid();

    // A trip far enough out that opening it doesn't refresh the weather, with stops saved before zones were stored.
    private static async Task<Guid> SeedAsync(TestDb store, params TripStop[] stops)
    {
        await using var db = store.Open(Me);
        var start = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(60);
        var trip = new Trip { OwnerId = Me, Name = "Away", Destination = stops[0].Place, StartDate = start, EndDate = start.AddDays(stops.Length - 1), Stops = [.. stops] };
        db.Trips.Add(trip);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        return trip.Id;
    }

    private static TripStop Legacy(string place, double lat, double lon) => new() { Place = place, Label = place, Latitude = lat, Longitude = lon };

    private static TripService Trips(CloakroomDb db, FakeHandler handler)
    {
        var current = new CurrentAccount { Id = Me };
        var weather = new WeatherService(new FakeHttpFactory(handler), db, current, NullLogger<WeatherService>.Instance);
        return new TripService(db, current, null!, weather, Links.None);
    }

    private static async Task<List<TripStop>> StopsAsync(TestDb store, Guid id)
    {
        await using var db = store.Open(Me);
        return (await db.Trips.AsNoTracking().SingleAsync(t => t.Id == id, TestContext.Current.CancellationToken)).Stops;
    }

    [Fact]
    public async Task Opening_a_trip_gives_older_stops_their_time_zone_from_their_coordinates()
    {
        using var store = new TestDb();
        var id = await SeedAsync(store, Legacy("Tokyo", 35.68, 139.69), new TripStop { Place = "Lisbon", Latitude = 38.72, Longitude = -9.14, TimeZone = "Europe/Lisbon" });
        var handler = new FakeHandler(r => FakeHandler.Text("""{"timezone":"Asia/Tokyo"}""", "application/json"));

        await using (var db = store.Open(Me)) await Trips(db, handler).OpenAsync(id);

        var url = Assert.Single(handler.Seen).Request.RequestUri!.ToString();
        Assert.StartsWith("https://api.open-meteo.com/v1/forecast?latitude=35.68&longitude=139.69&timezone=auto", url);
        Assert.Equal(["Asia/Tokyo", "Europe/Lisbon"], (await StopsAsync(store, id)).Select(s => s.TimeZone));
    }

    [Fact]
    public async Task A_failed_lookup_still_opens_the_trip_and_tries_again_next_time()
    {
        using var store = new TestDb();
        var id = await SeedAsync(store, Legacy("Tokyo", 35.68, 139.69));
        var down = new FakeHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.ServiceUnavailable));

        await using (var db = store.Open(Me)) Assert.NotNull(await Trips(db, down).OpenAsync(id));
        Assert.Null(Assert.Single(await StopsAsync(store, id)).TimeZone);

        var up = new FakeHandler(_ => FakeHandler.Text("""{"timezone":"Asia/Tokyo"}""", "application/json"));
        await using (var db = store.Open(Me)) await Trips(db, up).OpenAsync(id);
        Assert.Equal("Asia/Tokyo", Assert.Single(await StopsAsync(store, id)).TimeZone);
    }

    [Fact]
    public async Task Each_open_looks_up_only_a_few_stops()
    {
        using var store = new TestDb();
        var id = await SeedAsync(store, [.. Enumerable.Range(0, 5).Select(i => Legacy($"Stop {i}", 10 + i, 20 + i))]);
        var handler = new FakeHandler(_ => FakeHandler.Text("""{"timezone":"Asia/Dubai"}""", "application/json"));

        await using (var db = store.Open(Me)) await Trips(db, handler).OpenAsync(id);

        Assert.Equal(TripService.TimeZoneBackfillLimit, handler.Seen.Count);
        Assert.Equal(TripService.TimeZoneBackfillLimit, (await StopsAsync(store, id)).Count(s => s.TimeZone is not null));
    }

    [Fact]
    public async Task Stops_that_were_never_looked_up_are_left_to_the_weather_refresh()
    {
        using var store = new TestDb();
        var id = await SeedAsync(store, new TripStop { Place = "Somewhere" });
        var handler = new FakeHandler(_ => null);

        await using (var db = store.Open(Me)) await Trips(db, handler).OpenAsync(id);

        Assert.Empty(handler.Seen);
    }
}
