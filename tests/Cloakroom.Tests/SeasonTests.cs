namespace Cloakroom.Tests;

public class SeasonTests
{
    private static readonly HashSet<string> NoneDismissed = [];
    private static readonly WeatherContext December = new(3, -2, 0.1, 10, "Overcast", true, "Test forecast", "winter");
    private static readonly WeatherContext July = new(30, 21, 0.1, 10, "Clear", true, "Test forecast", "summer");

    private static Garment Tagged(string name, string category, params string[] seasons)
    {
        var g = Wardrobe.Piece(name, category, "navy");
        g.Seasons = [.. seasons];
        return g;
    }

    private static List<Garment> Closet(Garment top) =>
    [
        top,
        Tagged("Linen shorts", "shorts", "summer"),
        Wardrobe.Piece("Dark jeans", "jeans", "blue"),
        Wardrobe.Piece("White sneakers", "sneakers", "white"),
        Tagged("Wool coat", "coat", "winter"),
    ];

    [Fact]
    public void A_summer_polo_sits_out_a_cold_December_day()
    {
        var wardrobe = Closet(Tagged("Pique polo", "polo", "summer"));
        wardrobe.Add(Wardrobe.Piece("Oxford shirt", "shirt", "white"));

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", December, [], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, l =>
        {
            Assert.DoesNotContain(l.Pieces, p => p.Name is "Pique polo" or "Linen shorts");
            Assert.Contains(l.Pieces, p => p.Name == "Oxford shirt");
        });
    }

    [Fact]
    public void An_out_of_season_piece_is_still_used_when_nothing_else_fits()
    {
        var wardrobe = Closet(Tagged("Pique polo", "polo", "summer"));

        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", December, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.Name == "Pique polo");
    }

    [Fact]
    public void Summer_pieces_are_fine_on_a_hot_day_and_winter_ones_sit_out()
    {
        var wardrobe = Closet(Tagged("Pique polo", "polo", "summer"));
        wardrobe.Add(Tagged("Cable knit", "shirt", "winter"));

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", July, [], 0, 3), null, [], NoneDismissed);

        Assert.All(looks, l =>
        {
            Assert.Contains(l.Pieces, p => p.Name == "Pique polo");
            Assert.DoesNotContain(l.Pieces, p => p.Name is "Cable knit" or "Wool coat");
        });
    }

    [Fact]
    public void Without_weather_the_calendar_season_decides()
    {
        var wardrobe = Closet(Tagged("Pique polo", "polo", "summer"));
        wardrobe.Add(Tagged("Flannel shirt", "shirt", "autumn", "winter"));

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", null, [], 0, 3, Season: "winter"), null, [], NoneDismissed);

        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Name == "Pique polo"));
    }

    [Fact]
    public void A_pinned_piece_stays_even_out_of_season()
    {
        var polo = Tagged("Pique polo", "polo", "summer");
        var wardrobe = Closet(polo);
        wardrobe.Add(Wardrobe.Piece("Oxford shirt", "shirt", "white"));

        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", December, [polo.Id], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.GarmentId == polo.Id);
    }

    [Theory]
    [InlineData("all-season")]
    [InlineData("year-round")]
    public void Untagged_and_all_season_pieces_always_fit(string tag)
    {
        var wanted = SeasonFit.Wanted(December, null);

        Assert.True(SeasonFit.InSeason(Wardrobe.Piece("Tee", "t-shirt"), wanted));
        Assert.True(SeasonFit.InSeason(Tagged("Tee", "t-shirt", tag), wanted));
        Assert.True(SeasonFit.InSeason(Tagged("Fleece", "fleece", "fall", "winter"), wanted));
        Assert.False(SeasonFit.InSeason(Tagged("Polo", "polo", "summer"), wanted));
    }

    [Fact]
    public void A_running_kit_prefers_in_season_pieces()
    {
        var wardrobe = new List<Garment>
        {
            Tagged("Singlet", "running shirt", "summer"),
            Tagged("Thermal running top", "running shirt", "winter"),
            Wardrobe.Piece("Running tights", "running tights", "black"),
            Wardrobe.Piece("Trainers", "running shoes", "grey"),
        };

        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("running", December, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.Name == "Thermal running top");
        Assert.DoesNotContain(look.Pieces, p => p.Name == "Singlet");
    }

    [Fact]
    public void A_mild_winter_day_is_still_winter()
    {
        var february = new WeatherContext(13, 4, 0.2, 10, "Typical winter weather", false, "Typical", "winter");
        var wardrobe = Closet(Tagged("Pique polo", "polo", "spring", "summer"));
        wardrobe.Add(Wardrobe.Piece("Oxford shirt", "shirt", "white"));

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("travel", february, [], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Name == "Pique polo"));
        Assert.True(SeasonFit.InSeason(Tagged("Polo", "polo", "spring"), SeasonFit.Wanted(february with { Season = "spring" }, null)));
        Assert.True(SeasonFit.InSeason(Tagged("Jacket", "jacket", "autumn"), SeasonFit.Wanted(null, "spring")));
    }
}
