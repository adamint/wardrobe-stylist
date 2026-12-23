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
}
