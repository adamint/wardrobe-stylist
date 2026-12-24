namespace Cloakroom.Tests;

public class StyleEngineTests
{
    private static readonly HashSet<string> NoneDismissed = [];

    private static List<Garment> Everyday() =>
    [
        Wardrobe.Piece("Navy oxford shirt", "shirt", "navy"),
        Wardrobe.Piece("Gray pants", "pants", "gray"),
        Wardrobe.Piece("Orange tee", "t-shirt", "orange"),
        Wardrobe.Piece("White sneakers", "sneakers", "white"),
        Wardrobe.Piece("Camel coat", "coat", "camel"),
    ];

    [Fact]
    public void Locked_piece_is_always_in_the_look()
    {
        var wardrobe = Everyday();
        var tee = wardrobe.Single(g => g.Name == "Orange tee");
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [tee.Id], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, l => Assert.Contains(l.Pieces, p => p.GarmentId == tee.Id));
    }

    [Fact]
    public void Excluded_pieces_are_never_suggested()
    {
        var wardrobe = Everyday();
        var shirt = wardrobe.Single(g => g.Name == "Navy oxford shirt");
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [], 0, 3, [shirt.Id]), null, [], NoneDismissed);

        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.GarmentId == shirt.Id));
    }

    [Fact]
    public void Avoided_colors_lose_to_alternatives()
    {
        var wardrobe = Everyday();
        var profile = new StyleProfile { AvoidedColors = ["orange"] };
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [], 0, 1), profile, [], NoneDismissed).Single();

        Assert.DoesNotContain(look.Pieces, p => p.Name == "Orange tee");
    }

    [Fact]
    public void Reasons_are_specific_or_left_out()
    {
        var looks = StyleEngine.Suggest(Everyday(), new StyleRequest("dinner-party", Wardrobe.Cold, [], 0, 2), null, [], NoneDismissed);
        string[] generic = ["Tagged for", "Finishes the look", "Right level of dress", "Easy and comfortable"];

        Assert.All(looks.SelectMany(l => l.Pieces), p => Assert.DoesNotContain(generic, g => p.Reason.StartsWith(g)));
        Assert.Contains(looks.SelectMany(l => l.Pieces), p => p.Reason.StartsWith("Warm for"));
    }

    [Fact]
    public void Hiking_without_kit_lists_what_is_missing_instead_of_everyday_shoes()
    {
        var look = StyleEngine.Suggest(Everyday(), new StyleRequest("hiking", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.MissingItems ?? [], m => m.Contains("Hiking boots", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(look.Pieces, p => p.Name == "White sneakers");
    }

    [Fact]
    public void Hiking_uses_kit_made_for_it()
    {
        var wardrobe = Everyday();
        wardrobe.Add(Wardrobe.Piece("Trail runners", "hiking boots", "brown"));
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("hiking", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.Name == "Trail runners");
        Assert.DoesNotContain(look.MissingItems ?? [], m => m.Contains("Hiking boots", StringComparison.OrdinalIgnoreCase));
    }

    private static List<Garment> Tailored() =>
    [
        Wardrobe.Piece("White poplin shirt", "shirt", "white", formality: "business"),
        Wardrobe.Piece("Navy suit", "suit", "navy", formality: "business"),
        Wardrobe.Piece("Gray pants", "pants", "gray", formality: "business"),
        Wardrobe.Piece("Navy blazer", "blazer", "navy", formality: "business"),
        Wardrobe.Piece("Brown loafers", "loafers", "brown", formality: "business"),
        Wardrobe.Piece("Burgundy silk tie", "tie", "navy", formality: "business"),
        Wardrobe.Piece("Leather belt", "belt", "brown", formality: "business"),
        Wardrobe.Piece("Gray tee", "t-shirt", "gray", formality: "casual"),
        Wardrobe.Piece("Jeans", "jeans", "indigo", formality: "casual"),
        Wardrobe.Piece("White sneakers", "sneakers", "white", formality: "casual"),
    ];

    private static Look Single(List<Garment> wardrobe, string occasion, params Guid[] locked) =>
        StyleEngine.Suggest(wardrobe, new StyleRequest(occasion, Wardrobe.Mild, locked, 0, 1), null, [], NoneDismissed).Single();

    private static string[] Names(Look look) => look.Pieces.Select(p => p.Name).ToArray();

    [Fact]
    public void Business_wears_the_suit_with_a_shirt_and_shoes_and_no_second_trousers_or_jacket()
    {
        var look = Single(Tailored(), "business");

        Assert.Contains("Navy suit", Names(look));
        Assert.Contains("White poplin shirt", Names(look));
        Assert.Contains("Brown loafers", Names(look));
        Assert.Contains("Burgundy silk tie", Names(look));
        Assert.Contains("Leather belt", Names(look));
        Assert.DoesNotContain(look.Pieces, p => p.Slot == "bottom");
        Assert.DoesNotContain("Navy blazer", Names(look));
    }

    [Fact]
    public void A_locked_suit_forces_the_suit_shape_even_for_casual()
    {
        var wardrobe = Tailored();
        var suit = wardrobe.Single(g => g.Category == "suit");
        var look = Single(wardrobe, "casual", suit.Id);

        Assert.Contains(look.Pieces, p => p.GarmentId == suit.Id);
        Assert.DoesNotContain(look.Pieces, p => p.Slot is "bottom" or "dress");
        Assert.Contains(look.Pieces, p => p.Slot == "top");
    }

    [Fact]
    public void Casual_does_not_reach_for_the_suit()
    {
        var looks = StyleEngine.Suggest(Tailored(), new StyleRequest("casual", Wardrobe.Mild, [], 0, 3), null, [], NoneDismissed);

        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Slot == "suit"));
        Assert.All(looks, l => Assert.Contains(l.Pieces, p => p.Slot == "bottom"));
    }

    [Fact]
    public void Locked_trousers_keep_business_in_separates()
    {
        var wardrobe = Tailored();
        var pants = wardrobe.Single(g => g.Name == "Gray pants");
        var look = Single(wardrobe, "business", pants.Id);

        Assert.Contains(look.Pieces, p => p.GarmentId == pants.Id);
        Assert.DoesNotContain(look.Pieces, p => p.Slot == "suit");
    }

    [Fact]
    public void Cycling_picks_the_bike_jersey_and_bike_shorts_over_general_athletic_pieces()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Club jersey", "bike jersey", "red"),
            Wardrobe.Piece("Bibs", "bike shorts", "black"),
            Wardrobe.Piece("Gym shorts", "athletic shorts", "black", formality: "athletic"),
            Wardrobe.Piece("Running tee", "running shirt", "gray"),
            Wardrobe.Piece("Sneakers", "sneakers", "white", formality: "athletic"),
        ];
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("cycling", Wardrobe.Mild, [], 0, 3), null, [], NoneDismissed);

        Assert.All(looks, l => Assert.Contains("Bibs", Names(l)));
        Assert.Contains("Club jersey", Names(looks[0]));
    }

    [Fact]
    public void Running_tights_and_running_shirt_fill_the_running_kit()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Winter tights", "running tights", "black"),
            Wardrobe.Piece("Long sleeve", "running shirt", "blue"),
            Wardrobe.Piece("Pegasus", "running shoes", "white"),
        ];
        var look = Single(wardrobe, "running");

        Assert.Equal(["Long sleeve", "Pegasus", "Winter tights"], Names(look).Order());
        Assert.Empty(look.MissingItems ?? []);
    }

    [Fact]
    public void One_running_glove_fills_the_gloves_and_the_hat_is_left_out_in_the_cold()
    {
        var gloves = Wardrobe.Piece("Running gloves", "gloves", "black");
        gloves.Occasions = ["running"];
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Winter tights", "running tights", "black"),
            Wardrobe.Piece("Long sleeve", "running shirt", "blue"),
            Wardrobe.Piece("Pegasus", "running shoes", "white"),
            Wardrobe.Piece("Wind shell", "running jacket", "red"),
            gloves,
        ];
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("running", Wardrobe.Cold, [], 0, 3), null, [], NoneDismissed);

        Assert.Equal(["Long sleeve", "Pegasus", "Running gloves", "Wind shell", "Winter tights"], Names(looks[0]).Order());
        Assert.Empty(looks[0].MissingItems ?? []);
    }

    [Fact]
    public void Ski_gloves_never_stand_in_for_the_warm_hat()
    {
        var gloves = Wardrobe.Piece("Ski gloves", "gloves", "black");
        gloves.Occasions = ["ski"];
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Ski jacket", "ski jacket", "blue"),
            Wardrobe.Piece("Bibs", "ski pants", "black"),
            Wardrobe.Piece("Merino base layer", "fleece", "gray"),
            gloves,
        ];
        var look = Single(wardrobe, "ski");

        Assert.Contains("Ski gloves", Names(look));
        Assert.Equal(["Warm hat"], look.MissingItems ?? []);
    }

    [Fact]
    public void Running_pieces_are_borrowed_for_other_sports_and_say_so()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Tempo top", "running shirt", "gray"),
            Wardrobe.Piece("Split shorts", "running shorts", "black"),
            Wardrobe.Piece("Pegasus", "running shoes", "white"),
        ];

        foreach (var sport in new[] { "gym", "hiking", "tennis", "climbing", "yoga", "cycling" })
        {
            var look = Single(wardrobe, sport);
            var top = Assert.Single(look.Pieces, p => p.Slot == "top");
            Assert.Equal("Tempo top", top.Name);
            if (top.Reason.Contains("works here")) Assert.Contains("Your running shirt works here.", top.Reason);
            Assert.Contains(look.Pieces, p => p.Name == "Split shorts");
        }

        var gymTop = Single(wardrobe, "gym").Pieces.Single(p => p.Slot == "top");
        Assert.StartsWith("Your running shirt works here.", gymTop.Reason);
    }

    [Fact]
    public void Clearly_wrong_gear_is_not_borrowed()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Padded chamois bike shorts", "bike shorts", "black"),
            Wardrobe.Piece("Ski pants", "pants", "black", formality: "athletic"),
            Wardrobe.Piece("Swim trunks", "shorts", "blue", formality: "athletic"),
            Wardrobe.Piece("Football cleats", "boots", "black", formality: "athletic"),
        ];

        var hiking = Single(wardrobe, "hiking");
        Assert.DoesNotContain(hiking.Pieces, p => p.Slot is "bottom" or "shoes");
        Assert.Contains(hiking.MissingItems ?? [], m => m.StartsWith("Hiking pants"));

        var tennis = Single(wardrobe, "tennis");
        Assert.DoesNotContain(tennis.Pieces, p => p.Name is "Swim trunks" or "Padded chamois bike shorts" or "Football cleats");

        var gym = Single(wardrobe, "gym");
        Assert.DoesNotContain(gym.Pieces, p => p.Name == "Football cleats");

        // The same chamois shorts are right for the bike.
        Assert.Contains("Padded chamois bike shorts", Names(Single(wardrobe, "cycling")));
    }

    [Fact]
    public void Climbing_prefers_climbing_shoes_and_is_recognised_as_an_activity()
    {
        var climbingShoes = Wardrobe.Piece("Solutions", "shoes", "yellow");
        climbingShoes.Notes = "Climbing shoes";
        List<Garment> wardrobe = [climbingShoes];
        wardrobe.Add(Wardrobe.Piece("Court shoes", "sneakers", "white", formality: "athletic"));
        var look = Single(wardrobe, "climbing");

        Assert.Equal("climbing", Occasions.ActivityKey("Rock climbing"));
        Assert.Equal("climbing", Occasions.ActivityKey("bouldering"));
        Assert.Contains("Solutions", Names(look));
        Assert.DoesNotContain("Court shoes", Names(look));
    }

    [Fact]
    public void Gloves_and_hat_categories_fill_the_ski_kit()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Black gloves", "gloves", "black"),
            Wardrobe.Piece("Gray hat", "hat", "gray"),
        ];
        var look = Single(wardrobe, "ski");

        Assert.Contains("Black gloves", Names(look));
        Assert.Contains("Gray hat", Names(look));
    }

    [Fact]
    public void Ski_kit_skips_skirts_sun_hats_and_bib_shorts()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Ski jacket", "ski jacket", "blue"),
            Wardrobe.Piece("Court skirt", "skirt", "white", formality: "athletic"),
            Wardrobe.Piece("Cargo bib shorts", "bib shorts", "black", formality: "athletic"),
            Wardrobe.Piece("Packable straw sun hat", "hat", "beige"),
            Wardrobe.Piece("Merino base layer", "fleece", "gray"),
            Wardrobe.Piece("Black gloves", "gloves", "black"),
        ];
        var look = Single(wardrobe, "ski");

        Assert.DoesNotContain(look.Pieces, p => p.Name is "Court skirt" or "Cargo bib shorts" or "Packable straw sun hat");
        Assert.Equal(["Ski or snow pants", "Warm hat"], (look.MissingItems ?? []).Order());

        var ski = Occasions.Get("ski");
        var pants = ski.Kit!.Single(k => k.Slot == "bottom");
        Assert.True(Occasions.IsMadeFor(Wardrobe.Piece("Snowboarding pants", "pants", "black"), pants, ski));
        Assert.True(Occasions.IsMadeFor(Wardrobe.Piece("Skiing bibs", "pants", "red"), pants, ski));
    }

    [Fact]
    public void Every_chosen_piece_is_in_every_look_built_around_them()
    {
        var wardrobe = new List<Garment>
        {
            Wardrobe.Piece("White tee", "t-shirt", "white"),
            Wardrobe.Piece("Blue oxford shirt", "shirt", "light blue"),
            Wardrobe.Piece("Navy chinos", "chinos", "navy"),
            Wardrobe.Piece("Brown loafers", "loafers", "brown"),
            Wardrobe.Piece("Steel watch", "watch", "silver"),
            Wardrobe.Piece("Gray pants", "pants", "gray"),
            Wardrobe.Piece("Black boots", "boots", "black"),
            Wardrobe.Piece("Navy sweater", "sweater", "navy"),
        };
        var chosen = new[] { "White tee", "Blue oxford shirt", "Navy chinos", "Steel watch" }.Select(n => wardrobe.Single(g => g.Name == n)).ToList();

        var (sets, clashes) = StyleEngine.Together(chosen);
        Assert.Empty(clashes);
        var set = Assert.Single(sets);
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", null, set.Pieces.Select(g => g.Id).ToList(), 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, l => Assert.All(chosen, g => Assert.Contains(l.Pieces, p => p.GarmentId == g.Id)));
        Assert.All(looks, l => Assert.Single(l.Pieces, p => p.Slot == "bottom"));
    }

    [Fact]
    public void Chosen_pieces_that_clash_become_one_look_each()
    {
        var shirt = Wardrobe.Piece("Blue oxford shirt", "shirt");
        var chinos = Wardrobe.Piece("Navy chinos", "chinos");
        var jeans = Wardrobe.Piece("Dark jeans", "jeans");
        var dress = Wardrobe.Piece("Black dress", "dress");

        var (sets, clashes) = StyleEngine.Together([shirt, chinos, jeans, dress]);

        Assert.Equal([chinos.Id, jeans.Id, dress.Id], Assert.Single(clashes).Select(g => g.Id));
        Assert.Equal(3, sets.Count);
        Assert.All(sets, s => Assert.Contains(shirt, s.Pieces));
        Assert.Equal([chinos, jeans, dress], sets.Select(s => Assert.Single(s.Choice)));
    }

    [Fact]
    public void Weather_reasons_only_go_on_pieces_the_weather_touches()
    {
        var wardrobe = new List<Garment>
        {
            Wardrobe.Piece("White button-down shirt", "shirt", "white"),
            Wardrobe.Piece("Gray pants", "pants", "gray"),
            Wardrobe.Piece("Black leather shoes", "shoes", "black"),
            Wardrobe.Piece("Black grain leather belt", "belt", "black"),
            Wardrobe.Piece("Steel watch", "watch", "silver"),
        };
        var rain = new WeatherContext(15, 9, 0.8, 10, "Rain", true, "Test forecast");
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("work", rain, [], 0, 1), null, [], NoneDismissed);

        var look = Assert.Single(looks);
        Assert.Equal("", look.Pieces.Single(p => p.Name.EndsWith("belt")).Reason);
        Assert.Equal("", look.Pieces.Single(p => p.Name == "Steel watch").Reason);

        var cold = new WeatherContext(3, -2, 0.1, 10, "Cold", true, "Test forecast");
        var shirt = StyleEngine.Suggest(wardrobe, new StyleRequest("work", cold, [], 0, 1), null, [], NoneDismissed).Single().Pieces.Single(p => p.Slot == "top");
        Assert.DoesNotContain("Warm", shirt.Reason);
    }

    [Theory]
    [InlineData(2.5, "Warm for a 37° high.")]
    [InlineData(3.5, "Warm for a 38° high.")]
    [InlineData(-0.5, "Warm for a 31° high.")]
    public void Temperature_reasons_show_fahrenheit_rounded_like_the_page(double high, string reason)
    {
        var wardrobe = new List<Garment> { Wardrobe.Piece("Wool coat", "coat", "camel"), Wardrobe.Piece("Gray pants", "pants"), Wardrobe.Piece("Shirt", "shirt"), Wardrobe.Piece("Boots", "shoes") };
        var w = new WeatherContext(high, high - 5, 0.1, 10, "Cold", true, "Test forecast");
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", w, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Equal(reason, look.Pieces.Single(p => p.Slot == "outerwear").Reason);
    }

    [Fact]
    public void Trip_days_rotate_tops_wear_dress_shoes_for_business_and_reuse_bottoms()
    {
        var wardrobe = new List<Garment>
        {
            Wardrobe.Piece("White shirt", "shirt", "white", formality: "business"),
            Wardrobe.Piece("Blue shirt", "shirt", "light blue", formality: "business"),
            Wardrobe.Piece("Striped shirt", "shirt", "white", "striped", formality: "business"),
            Wardrobe.Piece("Gray pants", "pants", "gray", formality: "business"),
            Wardrobe.Piece("Navy pants", "pants", "navy", formality: "business"),
            Wardrobe.Piece("Charcoal pants", "pants", "charcoal", formality: "business"),
            Wardrobe.Piece("White sneakers", "sneakers", "white"),
            Wardrobe.Piece("Black oxfords", "shoes", "black"),
            Wardrobe.Piece("Brown brogues", "shoes", "brown"),
            Wardrobe.Piece("Navy coat", "coat", "navy"),
        };
        var entries = new List<TripEntry>();
        for (var day = 1; day <= 5; day++)
        {
            var plan = TripService.PlanSoFar(entries, day);
            var look = StyleEngine.Suggest(wardrobe, new StyleRequest("business", Wardrobe.Mild, [], day - 1, 1, Plan: plan), null, [], NoneDismissed).Single();
            entries.AddRange(look.Pieces.Select(p => new TripEntry { Kind = "outfit", Day = day, GarmentId = p.GarmentId, Label = p.Name }));
        }

        string? Worn(int day, string slot) => entries.Where(e => e.Day == day).Select(e => wardrobe.Single(g => g.Id == e.GarmentId))
            .FirstOrDefault(g => Slots.ForCategory(g.Category) == slot)?.Name;
        var tops = Enumerable.Range(1, 5).Select(d => Worn(d, "top")).ToList();
        Assert.Equal(3, tops.Distinct().Count());
        Assert.All(Enumerable.Range(2, 4), d => Assert.NotEqual(tops[d - 2], tops[d - 1]));
        Assert.DoesNotContain("White sneakers", Enumerable.Range(1, 5).Select(d => Worn(d, "shoes")));
        Assert.InRange(Enumerable.Range(1, 5).Select(d => Worn(d, "bottom")).Distinct().Count(), 2, 3);
        Assert.True(Enumerable.Range(1, 5).Select(d => string.Join('+', entries.Where(e => e.Day == d).Select(e => e.GarmentId).Order())).Distinct().Count() == 5);
    }

    // Roughly Adam's wardrobe, labels as sparse as the real ones. The shorts still carry a stale "chinos" category.
    private static List<Garment> AdamLike()
    {
        Garment P(string name, string category, string color, string? brand = null, string? fabric = null, string? formality = null,
            string[]? seasons = null, string[]? occasions = null)
        {
            var g = Wardrobe.Piece(name, category, color, brand: brand, formality: formality);
            g.Fabric = fabric;
            g.Seasons = [.. seasons ?? []];
            g.Occasions = [.. occasions ?? []];
            return g;
        }
        return
        [
            P("Organic cotton crew tee", "t-shirt", "white", "Everlane"),
            P("Minquiers Breton top", "long sleeve shirt", "navy", "Saint James"),
            P("Navy check flannel shirt", "shirt", "navy", "Uniqlo", "cotton flannel", seasons: ["fall", "winter"], occasions: ["casual", "errands", "outdoor"]),
            P("Light blue oxford shirt", "shirt", "light blue", "J.Crew"),
            P("Midweight pullover hoodie", "hoodie", "charcoal", "Reigning Champ"),
            P("Cashmere crew sweater", "sweater", "camel"),
            P("484 slim chinos", "chinos", "khaki", "Bonobos"),
            P("511 slim jeans", "jeans", "indigo", "Levi's"),
            P("Ponto Shorts", "chinos", "navy", "Vuori", "DreamKnit polyester elastane"),
            P("Achilles low sneakers", "sneakers", "white", "Common Projects", formality: "smart casual"),
            P("Iron Ranger boots", "boots", "brown", "Red Wing", formality: "smart casual", seasons: ["fall", "winter"], occasions: ["casual", "date", "winter-day"]),
            P("X Ultra 4 Mid GTX hiking boots", "hiking boots", "black", "Salomon", formality: "athletic", occasions: ["hiking", "outdoor"]),
            P("Suede penny loafers", "loafers", "brown"),
        ];
    }

    private static Garment Named(List<Garment> wardrobe, string name) => wardrobe.Single(g => g.Name == name);

    [Fact]
    public void Athletic_shorts_get_sneakers_and_easy_tops_not_boots_or_flannel()
    {
        var wardrobe = AdamLike();
        var shorts = Named(wardrobe, "Ponto Shorts");
        var bad = new[] { "Iron Ranger boots", "X Ultra 4 Mid GTX hiking boots", "Navy check flannel shirt", "Suede penny loafers" }
            .Select(n => Named(wardrobe, n).Id).ToHashSet();

        for (var seed = 0; seed < 5; seed++)
        {
            var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [shorts.Id], seed, 3), null, [], NoneDismissed);
            Assert.NotEmpty(looks);
            Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => bad.Contains(p.GarmentId)));
            Assert.Contains(looks, l => l.Pieces.Any(p => p.Name == "Achilles low sneakers"));
            Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Reason is "Pinned by you." or "A color you like."));
            Assert.All(looks, l => Assert.NotEmpty(l.Notes));
        }
    }

    [Fact]
    public void Shorts_in_winter_get_a_warm_easy_layer_and_a_caution()
    {
        var wardrobe = AdamLike();
        var shorts = Named(wardrobe, "Ponto Shorts");
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", null, [shorts.Id], 0, 3, Season: "winter"), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.Equal("Midweight pullover hoodie", looks[0].Pieces.Single(p => p.Slot == "layer").Name);
        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Name is "Cashmere crew sweater" or "Navy check flannel shirt" or "Iron Ranger boots"));
        Assert.All(looks, l => Assert.StartsWith("Shorts in winter", l.Caution));
    }

    [Fact]
    public void Unpinned_shorts_sit_out_winter()
    {
        var looks = StyleEngine.Suggest(AdamLike(), new StyleRequest("casual", null, [], 0, 3, Season: "winter"), null, [], NoneDismissed);
        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Name == "Ponto Shorts"));
    }

    [Fact]
    public void Flannel_with_jeans_and_work_boots_is_a_good_cold_look()
    {
        var wardrobe = AdamLike();
        var flannel = Named(wardrobe, "Navy check flannel shirt");
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Cold, [flannel.Id], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.Name == "511 slim jeans");
        Assert.Contains(look.Pieces, p => p.Name == "Iron Ranger boots");
    }

    [Fact]
    public void Hiking_still_picks_hiking_boots_and_town_looks_skip_them()
    {
        var wardrobe = AdamLike();
        var hike = StyleEngine.Suggest(wardrobe, new StyleRequest("hiking", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();
        Assert.Contains(hike.Pieces, p => p.Name == "X Ultra 4 Mid GTX hiking boots");

        var town = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [], 0, 3), null, [], NoneDismissed);
        Assert.All(town, l => Assert.DoesNotContain(l.Pieces, p => p.Name == "X Ultra 4 Mid GTX hiking boots"));
    }

    [Fact]
    public void Character_reads_the_name_and_brand_over_a_stale_category()
    {
        var wardrobe = AdamLike();
        Assert.Equal("athletic-shorts", Pairing.Of(Named(wardrobe, "Ponto Shorts")).Kind);
        Assert.Equal("work-boots", Pairing.Of(Named(wardrobe, "Iron Ranger boots")).Kind);
        Assert.Equal("hiking-boots", Pairing.Of(Named(wardrobe, "X Ultra 4 Mid GTX hiking boots")).Kind);
        Assert.Equal(["casual"], StyleEngine.DefaultOccasions([Named(wardrobe, "Ponto Shorts")]));
        Assert.Equal(["casual", "work"], StyleEngine.DefaultOccasions([Named(wardrobe, "484 slim chinos")]));
    }

    // AdamLike plus the dressier half of the wardrobe, with labels like the real ones.
    internal static List<Garment> AdamDressy()
    {
        Garment P(string name, string category, string color, string? formality = null, string[]? seasons = null, string[]? occasions = null)
        {
            var g = Wardrobe.Piece(name, category, color, formality: formality);
            g.Seasons = [.. seasons ?? []];
            g.Occasions = [.. occasions ?? []];
            return g;
        }
        var wardrobe = AdamLike();
        wardrobe.AddRange(
        [
            P("Bengal stripe poplin shirt", "shirt", "blue", occasions: ["work", "business"]),
            P("Merino crew jumper", "sweater", "navy", "smart casual", ["autumn", "winter"], ["work", "date", "travel"]),
            P("Grey wool trousers", "pants", "gray", "business", ["spring", "autumn", "winter"], ["work", "business", "dinner-party"]),
            P("Charcoal Lazio suit trousers", "suit pants", "charcoal", "formal", occasions: ["business", "formal", "wedding"]),
            P("Charcoal Lazio suit", "suit", "charcoal", "formal", occasions: ["business", "formal", "wedding"]),
            P("Ludlow unstructured blazer", "blazer", "navy", "business", ["spring", "autumn", "winter"], ["work", "date", "dinner-party"]),
            P("Park Avenue oxfords", "shoes", "black", "formal", occasions: ["business", "formal", "wedding"]),
            P("Wool topcoat", "coat", "camel", "business", ["winter"], ["work", "business", "winter-day"]),
            P("Beta Gore-Tex rain shell", "rain jacket", "teal", "athletic", occasions: ["hiking", "outdoor", "travel"]),
            P("Burgundy knit tie", "tie", "burgundy", "business", ["spring", "autumn", "winter"], ["work", "business"]),
            P("Brown leather dress belt", "belt", "brown", "business", occasions: ["work", "business", "formal"]),
        ]);
        return wardrobe;
    }

    // A drizzly December day: 40°F in the morning, 65°F in the afternoon, rain all but certain.
    internal static readonly WeatherContext Drizzle = new(18.3, 4.4, 1.0, 10, "Drizzle", true, "Test forecast", "winter");

    [Theory]
    [InlineData("work")]
    [InlineData("dinner-party")]
    public void Dressy_rain_looks_wear_dress_shoes_or_boots_a_topcoat_and_keep_the_suit_whole(string occasion)
    {
        var wardrobe = AdamDressy();
        for (var seed = 0; seed < 3; seed++)
        {
            var looks = StyleEngine.Suggest(wardrobe, new StyleRequest(occasion, Drizzle, [], seed, 3), null, [], NoneDismissed);
            Assert.Equal(3, looks.Count);
            Assert.All(looks, l =>
            {
                var names = l.Pieces.Select(p => p.Name).ToList();
                Assert.Contains(names, n => n is "Park Avenue oxfords" or "Iron Ranger boots");
                Assert.Contains("Wool topcoat", names);
                Assert.DoesNotContain("Beta Gore-Tex rain shell", names);
                Assert.False(names.Contains("Charcoal Lazio suit trousers") && names.Contains("Ludlow unstructured blazer"));
                // A brown belt never goes with black shoes: it's left out instead.
                Assert.False(names.Contains("Park Avenue oxfords") && names.Contains("Brown leather dress belt"));
            });
            var suit = Assert.Single(looks, l => l.Pieces.Any(p => p.Name == "Charcoal Lazio suit"));
            Assert.Contains(suit.Pieces, p => p.Name == "Burgundy knit tie");
            Assert.Contains(suit.Pieces, p => p.Name == "Park Avenue oxfords");
        }
        var dinner = StyleEngine.Suggest(wardrobe, new StyleRequest("dinner-party", Drizzle, [], 0, 3), null, [], NoneDismissed);
        // The best dinner-party look wears the dress shoes; the others may vary into leather boots with chinos.
        Assert.Contains(dinner[0].Pieces, p => p.Name == "Park Avenue oxfords");
        Assert.Contains(dinner, l => l.Pieces.Any(p => p.Name == "Iron Ranger boots"));
    }

    [Fact]
    public void Rain_keeps_white_sneakers_and_suede_home_and_a_cool_day_brings_out_the_knits()
    {
        var wardrobe = AdamDressy();
        foreach (var occasion in new[] { "casual", "date", "work", "travel" })
        {
            var looks = StyleEngine.Suggest(wardrobe, new StyleRequest(occasion, Drizzle, [], 0, 3), null, [], NoneDismissed);
            Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Name is "Achilles low sneakers" or "Suede penny loafers"));
            Assert.Contains(looks, l => l.Pieces.Any(p => p.Name is "Merino crew jumper" or "Cashmere crew sweater"));
        }
    }

    private static readonly WeatherContext Hot = new(30, 20, 0.05, 8, "Hot", true, "Test forecast");

    [Fact]
    public void Shorts_sandals_and_running_shoes_stay_home_for_work_on_a_hot_day()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("White oxford shirt", "shirt", "white", formality: "smart casual"),
            Wardrobe.Piece("Khaki chinos", "chinos", "khaki", formality: "smart casual"),
            Wardrobe.Piece("Baggies shorts", "shorts", "khaki", formality: "casual"),
            Wardrobe.Piece("Arizona sandals", "sandals", "tan", formality: "casual"),
            Wardrobe.Piece("Clifton 9 running shoes", "running shoes", "blue", formality: "athletic"),
            Wardrobe.Piece("Achilles low sneakers", "sneakers", "white", formality: "smart casual"),
        ];

        foreach (var occasion in new[] { "work", "dinner-party" })
        {
            var looks = StyleEngine.Suggest(wardrobe, new StyleRequest(occasion, Hot, [], 0, 3), null, [], NoneDismissed);
            Assert.NotEmpty(looks);
            Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Name is "Baggies shorts" or "Arizona sandals" or "Clifton 9 running shoes"));
        }
    }

    [Fact]
    public void A_suit_takes_dress_shoes_over_sneakers_and_no_sunglasses_at_a_wedding()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("White poplin shirt", "shirt", "white", formality: "business"),
            Wardrobe.Piece("Charcoal suit", "suit", "charcoal", formality: "formal"),
            Wardrobe.Piece("Achilles low sneakers", "sneakers", "white", formality: "smart casual"),
            Wardrobe.Piece("Black cap-toe oxfords", "shoes", "black", formality: "formal"),
            Wardrobe.Piece("Wayfarer sunglasses", "sunglasses", "black"),
        ];

        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("wedding", Hot, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.Name == "Black cap-toe oxfords");
        Assert.DoesNotContain(look.Pieces, p => p.Name == "Wayfarer sunglasses");
    }

    [Fact]
    public void Ski_gear_stays_out_of_everyday_looks_unless_tagged_for_them()
    {
        var ski = Wardrobe.Piece("Sabre insulated ski jacket", "jacket", "yellow", formality: "athletic");
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Gray tee", "t-shirt", "gray"),
            Wardrobe.Piece("Rinse jeans", "jeans", "indigo"),
            Wardrobe.Piece("White sneakers", "sneakers", "white"),
            Wardrobe.Piece("Navy rain shell", "rain jacket", "navy"),
            ski,
        ];
        var rain = new WeatherContext(16, 9, 0.9, 10, "Rain", true, "Test forecast");

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", rain, [], 0, 3), null, [], NoneDismissed);
        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.GarmentId == ski.Id));

        var kit = StyleEngine.Suggest(wardrobe, new StyleRequest("ski", Wardrobe.Cold, [], 0, 1), null, [], NoneDismissed).Single();
        Assert.Contains(kit.Pieces, p => p.GarmentId == ski.Id);
    }

    [Fact]
    public void A_ball_cap_or_sports_watch_only_joins_casual_clothes()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("White oxford shirt", "shirt", "white", formality: "smart casual"),
            Wardrobe.Piece("Cashmere crew", "sweater", "camel", formality: "smart casual"),
            Wardrobe.Piece("Rinse jeans", "jeans", "indigo", formality: "casual"),
            Wardrobe.Piece("Iron Ranger boots", "boots", "brown", formality: "smart casual"),
            Wardrobe.Piece("Down parka", "parka", "navy", formality: "casual"),
            Wardrobe.Piece("Trucker cap", "cap", "navy", formality: "casual"),
            Wardrobe.Piece("Forerunner sports watch", "watch", "black", formality: "athletic"),
        ];
        var day = new WeatherContext(14, 6, 0.1, 10, "Cool", true, "Test forecast");

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("winter-day", day, [], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.Name is "Trucker cap" or "Forerunner sports watch"));
    }

    [Fact]
    public void Black_dress_shoes_lose_to_brown_boots_with_khaki_chinos()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("Light blue oxford shirt", "shirt", "light blue", formality: "smart casual"),
            Wardrobe.Piece("Khaki chinos", "chinos", "khaki", formality: "smart casual"),
            Wardrobe.Piece("Black Park Avenue oxfords", "shoes", "black", formality: "formal"),
            Wardrobe.Piece("Brown chukka boots", "boots", "brown", formality: "smart casual"),
        ];

        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("date", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.Name == "Brown chukka boots");
    }

    [Fact]
    public void A_cotton_jersey_tee_isnt_cycling_kit_but_the_gym_ignores_the_season()
    {
        var breton = Wardrobe.Piece("Breton top", "long sleeve shirt", "ecru", formality: "casual");
        breton.Fabric = "heavy cotton jersey";
        var cycling = Occasions.Get("cycling");
        Assert.False(Occasions.IsMadeFor(breton, cycling.Kit![0], cycling));

        var tank = Wardrobe.Piece("Dri-FIT tank", "running shirt", "black", formality: "athletic");
        tank.Seasons = ["summer"];
        List<Garment> wardrobe =
        [
            tank,
            Wardrobe.Piece("Training shorts", "athletic shorts", "black", formality: "athletic"),
            Wardrobe.Piece("Training shoes", "training shoes", "gray", formality: "athletic"),
        ];
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("gym", null, [], 0, 1, Season: "winter"), null, [], NoneDismissed).Single();
        Assert.Contains(look.Pieces, p => p.GarmentId == tank.Id);
    }

    [Fact]
    public void A_mild_afternoon_after_a_cold_morning_gets_pants_and_a_jacket()
    {
        List<Garment> wardrobe =
        [
            Wardrobe.Piece("White tee", "t-shirt", "white", formality: "casual"),
            Wardrobe.Piece("Gray hoodie", "hoodie", "gray", formality: "casual"),
            Wardrobe.Piece("Black shorts", "shorts", "black", formality: "casual"),
            Wardrobe.Piece("Navy chinos", "chinos", "navy", formality: "casual"),
            Wardrobe.Piece("White sneakers", "sneakers", "white", formality: "casual"),
            Wardrobe.Piece("Denim jacket", "jacket", "blue", formality: "casual"),
        ];
        // 58°F high, 42°F low.
        var day = new WeatherContext(14.3, 5.4, 0.2, 15, "Cloudy", true, "forecast");
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", day, [], 0, 1), null, [], NoneDismissed).Single();
        var names = look.Pieces.Select(p => p.Name).ToList();
        Assert.Contains("Navy chinos", names);
        Assert.Contains("Denim jacket", names);
    }
}
