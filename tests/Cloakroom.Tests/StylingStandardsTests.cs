namespace Cloakroom.Tests;

// Fashion-standard checks across a realistic wardrobe, every everyday occasion and a spread of weather. Each rule is
// one a stylist would never break: dance shoes stay for dancing, shorts wait for warm days, weddings get the suit.
public class StylingStandardsTests(ITestOutputHelper output)
{
    private static readonly HashSet<string> NoneDismissed = [];

    // A real December day: 67°F high, 42°F low and rain all day.
    private static readonly WeatherContext WetDecember = new(19.4, 5.6, 0.98, 15, "Rain", true, "Test forecast", "winter");
    private static readonly WeatherContext ColdDry = new(2, -4, 0.1, 10, "Clear", true, "Test forecast", "winter");
    private static readonly WeatherContext ColdRain = new(7, 3, 0.85, 20, "Rain", true, "Test forecast", "winter");
    private static readonly WeatherContext Cool = new(15, 6, 0.1, 10, "Partly cloudy", true, "Test forecast", "spring");
    private static readonly WeatherContext Mild = new(18, 10, 0.1, 10, "Mild", true, "Test forecast", "spring");
    private static readonly WeatherContext Hot = new(31, 22, 0.05, 8, "Sunny", true, "Test forecast", "summer");
    private static readonly WeatherContext HotRain = new(29, 23, 0.7, 12, "Thunderstorms", true, "Test forecast", "summer");

    public static readonly TheoryData<string> Weathers = new() { "wet-december", "cold-dry", "cold-rain", "cool", "mild", "hot", "hot-rain" };

    private static WeatherContext Weather(string key) => key switch
    {
        "wet-december" => WetDecember,
        "cold-dry" => ColdDry,
        "cold-rain" => ColdRain,
        "cool" => Cool,
        "mild" => Mild,
        "hot" => Hot,
        _ => HotRain,
    };

    private static readonly string[] Everyday =
        ["casual", "errands", "work-from-home", "work", "business", "date", "dinner-party", "winter-day", "formal", "wedding", "outdoor", "travel"];

    // Modeled on a real closet: mostly unlabeled, the way people actually add things.
    private static List<Garment> Closet() =>
    [
        Wardrobe.Piece("Foray II Rain Jacket", "rain jacket", "Orange and Slate", brand: "Outdoor Research"),
        Wardrobe.Piece("Crewneck Sweatshirt", "sweatshirt", "Navy"),
        Wardrobe.Piece("Gray pullover hoodie", "hoodie", "gray"),
        Wardrobe.Piece("Ponto Performance Short", "shorts", "Light taupe heather", brand: "Vuori"),
        Wardrobe.Piece("Khaki chino shorts", "shorts", "khaki"),
        Wardrobe.Piece("Urbano Dance Sneakers", "sneakers", "Black"),
        Wardrobe.Piece("Achilles Low sneakers", "sneakers", "white", brand: "Common Projects"),
        Wardrobe.Piece("Pegasus 41", "running shoes", "black", brand: "Nike"),
        Wardrobe.Piece("X Ultra 4 hiking boots", "hiking boots", "brown", brand: "Salomon"),
        Wardrobe.Piece("Dark brown cap-toe oxfords", "shoes", "dark brown"),
        Wardrobe.Piece("Black cap-toe oxfords", "shoes", "black"),
        Wardrobe.Piece("Brown leather Chelsea boots", "boots", "brown"),
        Wardrobe.Piece("Khaki chinos", "chinos", "khaki"),
        Wardrobe.Piece("Navy chinos", "chinos", "navy"),
        Wardrobe.Piece("Dark wash jeans", "jeans", "indigo"),
        Wardrobe.Piece("Charcoal wool trousers", "pants", "charcoal"),
        Wardrobe.Piece("White oxford shirt", "shirt", "white"),
        Wardrobe.Piece("Light blue oxford shirt", "shirt", "light blue"),
        Wardrobe.Piece("White poplin dress shirt", "shirt", "white"),
        Wardrobe.Piece("White tee", "t-shirt", "white"),
        Wardrobe.Piece("Gray tee", "t-shirt", "gray"),
        Wardrobe.Piece("Navy polo", "polo", "navy"),
        Wardrobe.Piece("Navy wool suit", "suit", "navy"),
        Wardrobe.Piece("Navy blazer", "blazer", "navy"),
        Wardrobe.Piece("Navy grenadine tie", "tie", "navy"),
        Wardrobe.Piece("Brown leather belt", "belt", "brown"),
        Wardrobe.Piece("Black leather belt", "belt", "black"),
        Wardrobe.Piece("Camel wool overcoat", "coat", "camel"),
        Wardrobe.Piece("Gray merino sweater", "sweater", "gray"),
        Wardrobe.Piece("Navy cashmere sweater", "sweater", "navy"),
        Wardrobe.Piece("Silver dress watch", "watch", "silver"),
        Wardrobe.Piece("Dri-FIT running shirt", "running shirt", "gray", brand: "Nike"),
        Wardrobe.Piece("Black running shorts", "running shorts", "black", brand: "Nike"),
    ];

    private static IReadOnlyList<Look> Suggest(List<Garment> closet, string occasion, WeatherContext? weather, int seed = 0, int count = 3) =>
        StyleEngine.Suggest(closet, new StyleRequest(occasion, weather, [], seed, count), null, [], NoneDismissed);

    private static IEnumerable<(string Occasion, string Weather, Look Look)> Matrix(List<Garment> closet, IEnumerable<string>? occasions = null, IEnumerable<string>? weathers = null)
    {
        foreach (var occasion in occasions ?? Everyday)
            foreach (var w in weathers ?? Weathers.Select(x => (string)x.Data))
                foreach (var seed in new[] { 0, 1, 2 })
                    foreach (var look in Suggest(closet, occasion, Weather(w), seed))
                        yield return (occasion, w, look);
    }

    private static Garment Piece(List<Garment> closet, Look look, LookPiece p) => closet.Single(g => g.Id == p.GarmentId);
    private static IEnumerable<Garment> Pieces(List<Garment> closet, Look look) => look.Pieces.Select(p => Piece(closet, look, p));
    private static string Describe(string occasion, string weather, Look look) => $"{occasion} / {weather}: {string.Join(" + ", look.Pieces.Select(p => p.Name))}";

    [Fact]
    public void Specialty_shoes_never_go_into_everyday_looks()
    {
        var closet = Closet();
        string[] specialty = ["Urbano Dance Sneakers", "Pegasus 41"];
        foreach (var (occasion, weather, look) in Matrix(closet))
        {
            Assert.False(look.Pieces.Any(p => specialty.Contains(p.Name)), Describe(occasion, weather, look));
            if (occasion is not ("outdoor" or "travel" or "winter-day"))
                Assert.False(look.Pieces.Any(p => p.Name == "X Ultra 4 hiking boots"), Describe(occasion, weather, look));
        }
    }

    [Fact]
    public void Other_specialty_shoes_stay_out_too()
    {
        var closet = Closet();
        closet.AddRange(
        [
            Wardrobe.Piece("Predator soccer cleats", "shoes", "black"),
            Wardrobe.Piece("Tarantulace climbing shoes", "shoes", "orange"),
            Wardrobe.Piece("RC5 cycling shoes", "shoes", "white"),
            Wardrobe.Piece("Spikeless golf shoes", "shoes", "white"),
            Wardrobe.Piece("Shearling slippers", "shoes", "brown"),
            Wardrobe.Piece("Reef water shoes", "shoes", "black"),
        ]);
        string[] specialty = ["Predator soccer cleats", "Tarantulace climbing shoes", "RC5 cycling shoes", "Spikeless golf shoes", "Shearling slippers", "Reef water shoes"];
        foreach (var (occasion, weather, look) in Matrix(closet, ["casual", "errands", "date", "work", "outdoor", "travel"], ["cold-rain", "mild", "hot"]))
            Assert.False(look.Pieces.Any(p => specialty.Contains(p.Name)), Describe(occasion, weather, look));
    }

    [Fact]
    public void Dance_sneakers_are_the_only_shoes_too_specialized_to_wear_when_the_closet_has_nothing_else()
    {
        var closet = Closet().Where(g => Slots.ForCategory(g.Category) != "shoes" || g.Name == "Urbano Dance Sneakers").ToList();
        var look = Suggest(closet, "casual", Mild).First();

        Assert.DoesNotContain(look.Pieces, p => p.Name == "Urbano Dance Sneakers");
        Assert.Contains("shoes", look.MissingSlots);
    }

    [Fact]
    public void Activities_wear_their_own_shoes()
    {
        var closet = Closet();
        var expected = new Dictionary<string, string>
        {
            ["dance"] = "Urbano Dance Sneakers",
            ["running"] = "Pegasus 41",
            ["gym"] = "Pegasus 41",
            ["hiking"] = "X Ultra 4 hiking boots",
        };
        foreach (var (activity, shoe) in expected)
        {
            var looks = Suggest(closet, activity, Mild);
            Assert.NotEmpty(looks);
            Assert.All(looks, l => Assert.Contains(l.Pieces, p => p.Name == shoe));
        }
    }

    [Fact]
    public void Dance_is_an_activity_people_can_pick()
    {
        var dance = Occasions.Get("dance");

        Assert.Equal("dance", dance.Key);
        Assert.True(dance.IsActivity);
        Assert.Equal("dance", Occasions.ActivityKey("salsa class"));
        Assert.Equal("dance", Occasions.ActivityKey("dancing"));
        Assert.Equal(Occasions.Activities.Select(a => a.Key).Order(), Specialty.Activities.Order());
    }

    [Theory]
    [InlineData("Urbano Dance Sneakers", "sneakers", "dance")]
    [InlineData("Pegasus 41", "running shoes", "running")]
    [InlineData("Metcon 9", "training shoes", "gym")]
    [InlineData("Tarantulace", "climbing shoes", "climbing")]
    [InlineData("RC5 road shoes", "cycling shoes", "cycling")]
    [InlineData("X Ultra 4 GTX", "hiking boots", "hiking")]
    public void Labeling_tags_specialty_shoes_with_their_activity(string name, string category, string activity)
    {
        var g = new Garment { Category = "unknown" };
        LabelAi.Apply(g, $$"""{"name":"{{name}}","category":"{{category}}","color":"black"}""", null);

        Assert.Contains(activity, g.Occasions);
    }

    [Fact]
    public void Labeling_leaves_everyday_shoes_and_set_occasions_alone()
    {
        var sneakers = new Garment { Category = "unknown" };
        LabelAi.Apply(sneakers, """{"name":"White leather sneakers","category":"sneakers"}""", null);
        Assert.Empty(sneakers.Occasions);

        var tagged = new Garment { Category = "unknown", Occasions = ["casual"], ConfirmedFields = ["occasions"] };
        LabelAi.Apply(tagged, """{"name":"Dance sneakers","category":"sneakers"}""", null);
        Assert.Equal(["casual"], tagged.Occasions);
    }

    [Fact]
    public void Shorts_wait_for_genuinely_warm_weather()
    {
        var closet = Closet();
        foreach (var (occasion, weather, look) in Matrix(closet, weathers: ["wet-december", "cold-dry", "cold-rain", "cool", "mild"]))
            Assert.False(look.Pieces.Any(p => Pairing.Of(Piece(closet, look, p)).Has("shorts")), Describe(occasion, weather, look));
    }

    [Fact]
    public void Shorts_are_still_offered_on_a_hot_casual_day()
    {
        var closet = Closet();
        var looks = Enumerable.Range(0, 4).SelectMany(seed => Suggest(closet, "casual", Hot, seed)).ToList();

        Assert.Contains(looks, l => Pieces(closet, l).Any(g => Pairing.Of(g).Has("shorts")));
        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Slot is "outerwear" or "layer"));
    }

    [Fact]
    public void The_wet_december_casual_look_is_dressed_for_a_cold_wet_day()
    {
        var closet = Closet();
        foreach (var seed in new[] { 0, 1, 2, 3 })
        {
            var look = Suggest(closet, "casual", WetDecember, seed).First();
            var pieces = Pieces(closet, look).ToList();
            var describe = Describe("casual", "wet-december", look);

            Assert.True(pieces.Any(g => Slots.ForCategory(g.Category) == "outerwear"), describe);
            Assert.True(pieces.Any(g => Slots.ForCategory(g.Category) == "bottom" && !Pairing.Of(g).Has("shorts")), describe);
            // White leather sneakers on a soaked street are a cleaning job.
            Assert.False(pieces.Any(g => g.Name == "Achilles Low sneakers"), describe);
        }
    }

    [Fact]
    public void Dressy_occasions_are_built_on_the_suit_with_proper_shirt_and_shoes()
    {
        var closet = Closet();
        foreach (var (occasion, weather, look) in Matrix(closet, ["wedding", "formal", "business"]))
        {
            var pieces = Pieces(closet, look).ToList();
            var describe = Describe(occasion, weather, look);
            var kinds = pieces.Select(g => Pairing.Of(g).Kind).ToList();

            Assert.True(pieces.Any(g => g.Name == "Navy wool suit"), describe);
            Assert.True(pieces.Any(g => g.Name == "White poplin dress shirt" || g.Name.Contains("oxford shirt")), describe);
            Assert.True(kinds.Contains("dress-shoes"), describe);
            Assert.False(kinds.Any(k => k is "polo" or "tee" or "hoodie" or "sweatshirt" or "athletic-top" or "sneakers" or "running-shoes" or "jeans"), describe);
            Assert.False(pieces.Any(g => Pairing.Of(g).Has("shorts") || Pairing.Of(g).Has("technical")), describe);
        }
    }

    [Fact]
    public void A_wedding_never_gets_a_polo_even_when_it_is_labeled_dressy()
    {
        var closet = Closet();
        closet.Single(g => g.Name == "Navy polo").Formality = "business casual";
        foreach (var (occasion, weather, look) in Matrix(closet, ["wedding", "business", "formal"], ["mild", "hot"]))
            Assert.False(look.Pieces.Any(p => p.Name == "Navy polo"), Describe(occasion, weather, look));
    }

    [Fact]
    public void A_suit_kept_as_jacket_and_trousers_is_still_worn_to_a_wedding()
    {
        var closet = Closet().Where(g => g.Name != "Navy wool suit").ToList();
        closet.Add(Wardrobe.Piece("Charcoal Lazio suit jacket", "suit jacket", "charcoal"));
        closet.Add(Wardrobe.Piece("Charcoal Lazio suit trousers", "suit pants", "charcoal"));
        foreach (var w in new[] { "mild", "hot", "cold-rain" })
        {
            foreach (var look in Suggest(closet, "wedding", Weather(w)))
            {
                var names = look.Pieces.Select(p => p.Name).ToList();
                Assert.True(names.Contains("Charcoal Lazio suit jacket") && names.Contains("Charcoal Lazio suit trousers"), Describe("wedding", w, look));
                Assert.DoesNotContain("Navy polo", names);
            }
        }
    }

    [Fact]
    public void Dressy_looks_match_the_belt_to_the_shoes()
    {
        var closet = Closet();
        foreach (var (occasion, weather, look) in Matrix(closet, ["wedding", "business", "formal", "dinner-party", "work"]))
        {
            var pieces = Pieces(closet, look).ToList();
            var belt = pieces.FirstOrDefault(g => Accessories.Kind(g).Kind == "belt");
            var shoes = pieces.FirstOrDefault(g => Slots.ForCategory(g.Category) == "shoes");
            if (belt is null || shoes is null || Accessories.LeatherTone(shoes.Color) is not { } tone) continue;
            Assert.True(Accessories.LeatherTone(belt.Color) == tone, Describe(occasion, weather, look));
        }
    }

    [Fact]
    public void Athletic_pieces_stay_out_of_dressed_up_looks()
    {
        var closet = Closet();
        foreach (var (occasion, weather, look) in Matrix(closet, ["work", "date", "dinner-party", "business", "formal", "wedding"]))
            Assert.False(Pieces(closet, look).Any(g => Pairing.Of(g).Family == StyleFamily.Athletic), Describe(occasion, weather, look));
    }

    [Fact]
    public void Notes_only_name_pieces_the_look_has()
    {
        var closet = Closet();
        foreach (var (occasion, weather, look) in Matrix(closet))
            foreach (var note in look.Notes)
                Assert.False(LookRanker.Mentions(note, look), $"{Describe(occasion, weather, look)} -> {note}");
    }

    [Fact]
    public void A_crewneck_sweatshirt_is_never_called_a_hoodie()
    {
        var closet = Closet().Where(g => g.Name != "Gray pullover hoodie").ToList();
        var shorts = closet.Single(g => g.Name == "Ponto Performance Short");
        var sweatshirt = closet.Single(g => g.Name == "Crewneck Sweatshirt");
        var looks = StyleEngine.Suggest(closet, new StyleRequest("casual", Mild, [shorts.Id, sweatshirt.Id], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks.SelectMany(l => l.Notes), n => Assert.DoesNotContain("hoodie", n, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("sweatshirt", Pairing.Of(sweatshirt).Kind);
    }

    [Fact]
    public void Pinned_shorts_on_a_cold_wet_day_come_with_a_caution()
    {
        var closet = Closet();
        var shorts = closet.Single(g => g.Name == "Ponto Performance Short");
        var look = StyleEngine.Suggest(closet, new StyleRequest("casual", WetDecember, [shorts.Id], 0, 1), null, [], NoneDismissed).Single();

        Assert.NotNull(look.Caution);
        Assert.Contains("shorts", look.Caution, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Pinned_dance_sneakers_stay_in_an_everyday_look()
    {
        var closet = Closet();
        var shoes = closet.Single(g => g.Name == "Urbano Dance Sneakers");
        var look = StyleEngine.Suggest(closet, new StyleRequest("casual", Weather("mild"), [shoes.Id], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.GarmentId == shoes.Id);
    }

    [Fact]
    public void A_bright_technical_shell_gives_way_to_a_neutral_coat_that_also_keeps_the_rain_off()
    {
        var closet = Closet();
        closet.Add(Wardrobe.Piece("Navy waterproof trench coat", "coat", "navy"));
        foreach (var occasion in new[] { "casual", "date", "work" })
            foreach (var seed in new[] { 0, 1, 2 })
            {
                var look = Suggest(closet, occasion, ColdRain, seed).First();
                Assert.False(look.Pieces.Any(p => p.Name == "Foray II Rain Jacket"), Describe(occasion, "cold-rain", look));
            }
    }

    [Fact]
    public void Print_sample_looks()
    {
        var closet = Closet();
        foreach (var (occasion, weather) in new[]
        {
            ("casual", "wet-december"), ("casual", "cold-dry"), ("casual", "hot"), ("casual", "hot-rain"), ("errands", "mild"),
            ("work", "cold-rain"), ("date", "mild"), ("dinner-party", "cool"), ("wedding", "hot"), ("wedding", "wet-december"),
            ("business", "cold-dry"), ("formal", "mild"), ("winter-day", "cold-dry"), ("outdoor", "cool"), ("travel", "wet-december"),
            ("dance", "mild"), ("gym", "cold-dry"), ("running", "cold-rain"),
        })
        {
            foreach (var look in Suggest(closet, occasion, Weather(weather), count: 2))
                output.WriteLine($"{Describe(occasion, weather, look)}  [{look.Score}] {string.Join(" | ", look.Notes)}");
        }
    }
}
