using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

public class AccessoryTests
{
    private static readonly HashSet<string> NoneDismissed = [];
    private static readonly WeatherContext Overcast = new(18, 10, 0.6, 10, "Overcast", true, "Test forecast");

    [Theory]
    [InlineData("tie", null, "neckwear", 1)]
    [InlineData("bow tie", null, "neckwear", 1)]
    [InlineData("sunglasses", null, "eyewear", 1)]
    [InlineData("beanie", null, "hat", 1)]
    [InlineData("necklace", null, "necklace", 3)]
    [InlineData("rings", null, "ring", 3)]
    [InlineData("earrings", null, "earrings", 1)]
    [InlineData("accessory", "Silver watch", "watch", 1)]
    [InlineData("accessory", "Lucky charm", "other", 6)]
    [InlineData("glasses", null, "glasses", 1)]
    [InlineData("accessory", "Ray-Ban sunglasses", "eyewear", 1)]
    public void Kind_reads_the_category_then_the_name(string category, string? name, string kind, int limit)
    {
        var info = Accessories.Kind(category, name);
        Assert.Equal(kind, info.Kind);
        Assert.Equal(limit, info.Limit);
    }

    [Fact]
    public void Single_kinds_allow_one_and_jewellery_stacks_to_three()
    {
        Assert.NotNull(Accessories.Problem([Wardrobe.Piece("Brown belt", "belt"), Wardrobe.Piece("Black belt", "belt")]));
        Assert.NotNull(Accessories.Problem([Wardrobe.Piece("Navy tie", "tie"), Wardrobe.Piece("Black bow tie", "bow tie")]));
        Assert.Null(Accessories.Problem([.. Enumerable.Range(1, 3).Select(n => Wardrobe.Piece($"Chain {n}", "necklace"))]));
        Assert.Equal("A look can hold up to 3 necklaces.",
            Accessories.Problem([.. Enumerable.Range(1, 4).Select(n => Wardrobe.Piece($"Chain {n}", "necklace"))]));
        Assert.Null(Accessories.Problem([Wardrobe.Piece("Belt", "belt"), Wardrobe.Piece("Watch", "watch"), Wardrobe.Piece("Tie", "tie"), Wardrobe.Piece("Shirt", "shirt")]));
    }

    [Fact]
    public void Necklaces_and_rings_go_out_but_stay_home_for_workouts()
    {
        var necklace = Wardrobe.Piece("Gold chain", "necklace");
        var ring = Wardrobe.Piece("Silver signet", "ring");
        foreach (var piece in new[] { necklace, ring })
        {
            Assert.True(Accessories.Suits(piece, Occasions.Get("casual"), cold: false));
            Assert.True(Accessories.Suits(piece, Occasions.Get("date"), cold: true));
            Assert.False(Accessories.Suits(piece, Occasions.Activities.First(), cold: false));
        }
    }

    [Fact]
    public void A_spare_band_is_not_a_second_watch_but_has_to_fit()
    {
        var seiko = Wardrobe.Piece("Seiko diver 20mm", "watch", "black");
        var apple = Wardrobe.Piece("Apple Watch 45mm", "watch", "silver");
        Assert.Equal("watch band", Accessories.Kind("watch band", "Navy NATO strap").Kind);
        Assert.Null(Accessories.Problem([seiko, Wardrobe.Piece("Navy NATO strap 20mm", "watch band")]));
        Assert.Equal("The tan leather strap 22mm doesn't fit the seiko diver 20mm.",
            Accessories.Problem([seiko, Wardrobe.Piece("Tan leather strap 22mm", "watch band")]));
        Assert.True(Accessories.BandFits(Wardrobe.Piece("Apple Watch sport loop 44mm", "watch band"), apple));
        Assert.False(Accessories.BandFits(Wardrobe.Piece("Apple Watch solo loop 41mm", "watch band"), apple));
        Assert.False(Accessories.BandFits(Wardrobe.Piece("Leather strap", "watch band"), apple));
        Assert.False(Accessories.BandFits(Wardrobe.Piece("Apple Watch milanese loop", "watch band"), seiko));
    }

    [Fact]
    public void Engine_puts_a_spare_band_only_on_a_watch_it_fits()
    {
        var wardrobe = Business();
        wardrobe.Single(g => g.Name == "Silver watch").Name = "Silver watch 20mm";
        var fits = Wardrobe.Piece("Brown leather strap 20mm", "watch band", "brown", formality: "business");
        var wrong = Wardrobe.Piece("Black leather strap 22mm", "watch band", "black", formality: "business");
        wardrobe.AddRange([fits, wrong]);

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("business", Overcast, [], 0, 3), null, [], NoneDismissed);
        Assert.NotEmpty(looks);
        Assert.All(looks, look =>
        {
            Assert.DoesNotContain(look.Pieces, p => p.GarmentId == wrong.Id);
            Assert.Single(look.Pieces, p => p.Category == "watch");
        });

        var pinned = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Overcast, [fits.Id], 0, 2), null, [], NoneDismissed);
        Assert.All(pinned, look => Assert.Contains(look.Pieces, p => p.Category == "watch"));
    }

    [Fact]
    public void Seven_accessories_are_too_many()
    {
        string[] categories = ["belt", "watch", "tie", "hat", "sunglasses", "necklace", "bracelet"];
        Assert.Equal("A look can hold up to 6 accessories.", Accessories.Problem([.. categories.Select(c => Wardrobe.Piece(c, c))]));
    }

    private static List<Garment> Business() =>
    [
        Wardrobe.Piece("White shirt", "shirt", "white", formality: "business"),
        Wardrobe.Piece("Charcoal pants", "pants", "charcoal", formality: "business"),
        Wardrobe.Piece("Black loafers", "loafers", "black", formality: "business"),
        Wardrobe.Piece("Navy tie", "tie", "navy", formality: "business"),
        Wardrobe.Piece("Brown belt", "belt", "brown", formality: "business"),
        Wardrobe.Piece("Black belt", "belt", "black", formality: "business"),
        Wardrobe.Piece("Silver watch", "watch", "silver", formality: "business"),
    ];

    [Fact]
    public void Business_look_wears_a_tie_a_belt_and_a_watch()
    {
        var looks = StyleEngine.Suggest(Business(), new StyleRequest("business", Overcast, [], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, look =>
        {
            var kinds = look.Pieces.Where(p => p.Slot == "accessory").Select(p => Accessories.Kind(p.Category, p.Name).Kind).ToList();
            Assert.Contains("neckwear", kinds);
            Assert.Contains("watch", kinds);
            Assert.Single(kinds, k => k == "belt");
        });
    }

    [Fact]
    public void Casual_look_skips_the_tie()
    {
        var looks = StyleEngine.Suggest(Business(), new StyleRequest("casual", Overcast, [], 0, 3), null, [], NoneDismissed);

        Assert.All(looks, look => Assert.DoesNotContain(look.Pieces, p => p.Category == "tie"));
    }

    [Fact]
    public void Locked_accessories_stay_and_their_kind_is_not_added_again()
    {
        var wardrobe = Business();
        var necklace = Wardrobe.Piece("Gold necklace", "necklace", "gold");
        var blackBelt = wardrobe.Single(g => g.Name == "Black belt");
        wardrobe.Add(necklace);

        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("business", Overcast, [necklace.Id, blackBelt.Id], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, look =>
        {
            Assert.Contains(look.Pieces, p => p.GarmentId == necklace.Id);
            Assert.Contains(look.Pieces, p => p.GarmentId == blackBelt.Id);
            Assert.DoesNotContain(look.Pieces, p => p.Name == "Brown belt");
            Assert.Contains(look.Pieces, p => p.Category == "watch");
        });
    }

    [Fact]
    public void Sunny_day_adds_sunglasses_and_cold_adds_hat_and_gloves()
    {
        var wardrobe = new List<Garment>
        {
            Wardrobe.Piece("Gray tee", "t-shirt", "gray"), Wardrobe.Piece("Jeans", "jeans", "indigo"), Wardrobe.Piece("Sneakers", "sneakers", "white"),
            Wardrobe.Piece("Coat", "coat", "camel"), Wardrobe.Piece("Aviators", "sunglasses", "gold"),
            Wardrobe.Piece("Wool beanie", "beanie", "gray"), Wardrobe.Piece("Leather gloves", "gloves", "brown"),
        };
        var sunny = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();
        var cold = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Cold, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(sunny.Pieces, p => p.Category == "sunglasses");
        Assert.Contains(cold.Pieces, p => p.Category == "beanie");
        Assert.Contains(cold.Pieces, p => p.Category == "gloves");
        Assert.DoesNotContain(cold.Pieces, p => p.Category == "sunglasses");
    }

    [Theory]
    [InlineData("Navy grenadine tie", "tie")]
    [InlineData("Black silk bow tie", "bow tie")]
    [InlineData("Ray-Ban shades", "sunglasses")]
    [InlineData("Tortoiseshell eyeglasses", "glasses")]
    [InlineData("Persol sunglasses", "sunglasses")]
    [InlineData("Brown leather belt", "belt")]
    [InlineData("Gray wool scarves", "scarf")]
    [InlineData("Trucker cap", "cap")]
    [InlineData("Lucky charm", null)]
    [InlineData("Gold signet", "ring")]
    [InlineData("Platinum wedding band", "ring")]
    [InlineData("Silver locket", "necklace")]
    [InlineData("Gold rope chain", "necklace")]
    [InlineData("Pearl earring", "earrings")]
    [InlineData("Brown leather watch strap", "watch band")]
    [InlineData("Leather band for Apple Watch", "watch band")]
    [InlineData("Apple Watch Sport Loop", "watch band")]
    [InlineData("Apple Watch Series 9", "watch")]
    public void Specific_accessory_comes_from_the_name(string name, string? category) =>
        Assert.Equal(category, Categories.SpecificAccessory(name));

    [Fact]
    public async Task Generic_accessories_move_to_the_category_their_name_says()
    {
        using var store = new TestDb();
        var tie = Wardrobe.Piece("Navy silk tie", "accessory", owner: Guid.NewGuid());
        var noted = Wardrobe.Piece("Gift from Sam", "accessory", owner: Guid.NewGuid());
        noted.Notes = "Polarized sunglasses";
        var charm = Wardrobe.Piece("Lucky charm", "accessory", owner: Guid.NewGuid());
        await using (var db = store.Open(Guid.Empty))
        {
            db.Garments.AddRange(tie, noted, charm);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
            Assert.Equal(2, await AccessoryMigration.ApplyAsync(db, TestContext.Current.CancellationToken));
            Assert.Equal(0, await AccessoryMigration.ApplyAsync(db, TestContext.Current.CancellationToken));
        }

        await using var check = store.Open(Guid.Empty);
        var categories = await check.Garments.IgnoreQueryFilters().ToDictionaryAsync(g => g.Name, g => g.Category, TestContext.Current.CancellationToken);
        Assert.Equal("tie", categories["Navy silk tie"]);
        Assert.Equal("sunglasses", categories["Gift from Sam"]);
        Assert.Equal("accessory", categories["Lucky charm"]);
    }

    [Fact]
    public void Labeling_turns_a_generic_accessory_into_the_kind_the_name_says()
    {
        var g = new Garment { Category = "unknown", Status = GarmentStatus.Draft };
        LabelAi.Apply(g, """{"name":"Navy knit tie","category":"Accessory"}""", null);
        Assert.Equal("tie", g.Category);
    }

    private static List<Garment> DateNight() =>
    [
        Wardrobe.Piece("Light blue oxford", "shirt", "light blue"),
        Wardrobe.Piece("Stone chinos", "chinos", "stone"),
        Wardrobe.Piece("Brown suede loafers", "loafers", "brown"),
        Wardrobe.Piece("Black belt", "belt", "black"),
        Wardrobe.Piece("Brown leather belt", "belt", "brown"),
        Wardrobe.Piece("Garmin Forerunner 265", "watch", "black"),
        Wardrobe.Piece("Trucker cap", "cap", "navy"),
        Wardrobe.Piece("Reading glasses", "glasses", "tortoise"),
        Wardrobe.Piece("Wool scarf", "scarf", "gray"),
        Wardrobe.Piece("Navy tie", "tie", "navy"),
    ];

    [Fact]
    public void Date_look_gets_a_belt_matching_the_shoes_and_no_cap_sports_watch_glasses_scarf_or_tie()
    {
        for (var seed = 0; seed < 4; seed++)
        {
            var looks = StyleEngine.Suggest(DateNight(), new StyleRequest("date", Overcast, [], seed, 3), null, [], NoneDismissed);
            Assert.NotEmpty(looks);
            Assert.All(looks, look =>
            {
                var accessories = look.Pieces.Where(p => p.Slot == "accessory").Select(p => p.Name).ToList();
                Assert.Contains("Brown leather belt", accessories);
                Assert.DoesNotContain(accessories, n => n is "Black belt" or "Garmin Forerunner 265" or "Trucker cap" or "Reading glasses" or "Wool scarf" or "Navy tie");
            });
        }
    }

    [Fact]
    public void Winter_coat_without_a_forecast_gets_a_scarf_and_a_beanie_stays_home_in_the_heat()
    {
        var wardrobe = new List<Garment>
        {
            Wardrobe.Piece("Gray tee", "t-shirt", "gray"), Wardrobe.Piece("Jeans", "jeans", "indigo"), Wardrobe.Piece("Boots", "boots", "brown"),
            Wardrobe.Piece("Wool coat", "coat", "camel"), Wardrobe.Piece("Wool scarf", "scarf", "gray"),
            Wardrobe.Piece("Wool beanie", "beanie", "gray"), Wardrobe.Piece("Straw hat", "hat", "natural"),
        };
        var winter = StyleEngine.Suggest(wardrobe, new StyleRequest("winter-day", null, [], 0, 1, Season: "winter"), null, [], NoneDismissed).Single();
        var hot = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", new WeatherContext(29, 20, 0.05, 8, "Sunny", true, "Test forecast"), [], 0, 1),
            null, [], NoneDismissed).Single();

        Assert.Contains(winter.Pieces, p => p.Category == "scarf");
        Assert.Contains(winter.Pieces, p => p.Category == "beanie");
        Assert.DoesNotContain(winter.Pieces, p => p.Name == "Straw hat");
        Assert.Contains(hot.Pieces, p => p.Name == "Straw hat");
        Assert.DoesNotContain(hot.Pieces, p => p.Category is "beanie" or "scarf");
    }

    private static OutfitService Outfits(CloakroomDb db, Guid owner) => new(db, new CurrentAccount { Id = owner }, Links.None, null!);

    [Fact]
    public async Task An_outfit_with_three_accessories_saves_and_reloads()
    {
        using var store = new TestDb();
        var owner = Guid.NewGuid();
        var pieces = new[] { "shirt", "pants", "loafers", "belt", "watch", "tie" }
            .Select(c => Wardrobe.Piece($"My {c}", c, owner: owner)).ToList();
        await using (var db = store.Open(owner))
        {
            db.Garments.AddRange(pieces);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        Guid id;
        await using (var db = store.Open(owner))
        {
            var items = pieces.Select(g => new OutfitSlot { GarmentId = g.Id, Slot = Slots.ForCategory(g.Category), Locked = g.Category == "watch" }).ToList();
            id = (await Outfits(db, owner).CreateAsync(new OutfitInput("Work", "business", items, null, null, null, null))).Id;
        }

        await using (var db = store.Open(owner))
        {
            var saved = await db.Outfits.FindAsync([id], TestContext.Current.CancellationToken);
            var accessories = saved!.Items.Where(i => i.Slot == "accessory").ToList();
            Assert.Equal(3, accessories.Count);
            Assert.Equal(pieces.Skip(3).Select(g => g.Id), accessories.Select(i => i.GarmentId));
            Assert.Single(accessories, i => i.Locked);
        }
    }

    [Fact]
    public async Task Saving_two_belts_is_refused()
    {
        using var store = new TestDb();
        var owner = Guid.NewGuid();
        var belts = new[] { Wardrobe.Piece("Brown belt", "belt", owner: owner), Wardrobe.Piece("Black belt", "belt", owner: owner) };
        await using var db = store.Open(owner);
        db.Garments.AddRange(belts);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);

        var items = belts.Select(g => new OutfitSlot { GarmentId = g.Id, Slot = "accessory" }).ToList();
        var error = await Assert.ThrowsAsync<ServiceException>(() => Outfits(db, owner).CreateAsync(new OutfitInput("Belts", null, items, null, null, null, null)));
        Assert.Equal("A look can hold one belt.", error.Message);
    }

    [Fact]
    public async Task Swapping_in_a_second_belt_replaces_the_first_and_a_ring_joins()
    {
        using var store = new TestDb();
        var owner = Guid.NewGuid();
        var brown = Wardrobe.Piece("Brown belt", "belt", owner: owner);
        var black = Wardrobe.Piece("Black belt", "belt", owner: owner);
        var watch = Wardrobe.Piece("Watch", "watch", owner: owner);
        var ring = Wardrobe.Piece("Signet ring", "ring", owner: owner);
        await using var db = store.Open(owner);
        db.Garments.AddRange(brown, black, watch, ring);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = Outfits(db, owner);
        var outfit = await service.CreateAsync(new OutfitInput("Look", null,
            [new() { GarmentId = brown.Id, Slot = "accessory" }, new() { GarmentId = watch.Id, Slot = "accessory" }], null, null, null, null));

        outfit = await service.SwapAsync(outfit.Id, "accessory", black.Id, null);
        Assert.Equal([black.Id, watch.Id], outfit.Items.Select(i => i.GarmentId));

        outfit = await service.SwapAsync(outfit.Id, "accessory", ring.Id, null);
        Assert.Equal([black.Id, watch.Id, ring.Id], outfit.Items.Select(i => i.GarmentId));
    }

    [Fact]
    public void One_swap_away_needs_a_single_new_piece_in_the_same_slot_and_kind()
    {
        var shirt = Wardrobe.Piece("White shirt", "shirt");
        var pants = Wardrobe.Piece("Gray pants", "pants");
        var chinos = Wardrobe.Piece("Stone chinos", "chinos");
        var coat = Wardrobe.Piece("Camel coat", "coat");
        var belt = Wardrobe.Piece("Brown belt", "belt");
        var otherBelt = Wardrobe.Piece("Black belt", "belt");
        var watch = Wardrobe.Piece("Watch", "watch");
        List<Garment> wardrobe = [shirt, pants, chinos, coat, belt, otherBelt, watch];
        var current = new HashSet<Guid> { shirt.Id, pants.Id, belt.Id };
        static LookPiece P(Garment g) => new(g.Id, Slots.ForCategory(g.Category), g.Name, "", g.Category);
        static Look L(params Garment[] pieces) => new("k", [.. pieces.Select(P)], 1, [], []);

        Assert.Equal(chinos.Id, OutfitService.SwapIn(L(shirt, chinos, belt), current, pants, wardrobe)?.GarmentId);
        Assert.Null(OutfitService.SwapIn(L(shirt, coat, belt), current, pants, wardrobe));
        Assert.Null(OutfitService.SwapIn(L(shirt, chinos, coat, belt), current, pants, wardrobe));
        Assert.Equal(otherBelt.Id, OutfitService.SwapIn(L(shirt, pants, otherBelt), current, belt, wardrobe)?.GarmentId);
        Assert.Null(OutfitService.SwapIn(L(shirt, pants, watch), current, belt, wardrobe));
    }
}
