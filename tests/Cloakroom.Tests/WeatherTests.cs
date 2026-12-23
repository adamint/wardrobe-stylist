namespace Cloakroom.Tests;

public class WeatherTests
{
    [Theory]
    [InlineData(2026, 1, 15, 47.6, "winter")]
    [InlineData(2026, 7, 15, 47.6, "summer")]
    [InlineData(2026, 1, 15, -33.9, "summer")]
    [InlineData(2026, 4, 20, -33.9, "autumn")]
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
}
