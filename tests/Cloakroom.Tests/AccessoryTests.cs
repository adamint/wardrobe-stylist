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
    public void Seven_accessories_are_too_many()
    {
        string[] categories = ["belt", "watch", "tie", "hat", "sunglasses", "necklace", "bracelet"];
        Assert.Equal("A look can hold up to 6 accessories.", Accessories.Problem([.. categories.Select(c => Wardrobe.Piece(c, c))]));
    }

    private static List<Garment> Business() =>
    [
        Wardrobe.Piece("White shirt", "shirt", "white", formality: "business"),
        Wardrobe.Piece("Charcoal trousers", "trousers", "charcoal", formality: "business"),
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
            Wardrobe.Piece("Grey tee", "t-shirt", "grey"), Wardrobe.Piece("Jeans", "jeans", "indigo"), Wardrobe.Piece("Sneakers", "sneakers", "white"),
            Wardrobe.Piece("Coat", "coat", "camel"), Wardrobe.Piece("Aviators", "sunglasses", "gold"),
            Wardrobe.Piece("Wool beanie", "beanie", "grey"), Wardrobe.Piece("Leather gloves", "gloves", "brown"),
        };
        var sunny = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();
        var cold = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Cold, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(sunny.Pieces, p => p.Category == "sunglasses");
        Assert.Contains(cold.Pieces, p => p.Category == "beanie");
        Assert.Contains(cold.Pieces, p => p.Category == "gloves");
        Assert.DoesNotContain(cold.Pieces, p => p.Category == "sunglasses");
    }

    private static OutfitService Outfits(CloakroomDb db, Guid owner) => new(db, new CurrentAccount { Id = owner }, Links.None, null!);

    [Fact]
    public async Task An_outfit_with_three_accessories_saves_and_reloads()
    {
        using var store = new TestDb();
        var owner = Guid.NewGuid();
        var pieces = new[] { "shirt", "trousers", "loafers", "belt", "watch", "tie" }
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
        var trousers = Wardrobe.Piece("Grey trousers", "trousers");
        var chinos = Wardrobe.Piece("Stone chinos", "chinos");
        var coat = Wardrobe.Piece("Camel coat", "coat");
        var belt = Wardrobe.Piece("Brown belt", "belt");
        var otherBelt = Wardrobe.Piece("Black belt", "belt");
        var watch = Wardrobe.Piece("Watch", "watch");
        List<Garment> wardrobe = [shirt, trousers, chinos, coat, belt, otherBelt, watch];
        var current = new HashSet<Guid> { shirt.Id, trousers.Id, belt.Id };
        static LookPiece P(Garment g) => new(g.Id, Slots.ForCategory(g.Category), g.Name, "", g.Category);
        static Look L(params Garment[] pieces) => new("k", [.. pieces.Select(P)], 1, [], []);

        Assert.Equal(chinos.Id, OutfitService.SwapIn(L(shirt, chinos, belt), current, trousers, wardrobe)?.GarmentId);
        Assert.Null(OutfitService.SwapIn(L(shirt, coat, belt), current, trousers, wardrobe));
        Assert.Null(OutfitService.SwapIn(L(shirt, chinos, coat, belt), current, trousers, wardrobe));
        Assert.Equal(otherBelt.Id, OutfitService.SwapIn(L(shirt, trousers, otherBelt), current, belt, wardrobe)?.GarmentId);
        Assert.Null(OutfitService.SwapIn(L(shirt, trousers, watch), current, belt, wardrobe));
    }
}
