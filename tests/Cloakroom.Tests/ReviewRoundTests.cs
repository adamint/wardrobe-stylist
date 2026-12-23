namespace Cloakroom.Tests;

public class ReviewRoundTests : IDisposable
{
    private static readonly HashSet<string> NoneDismissed = [];
    private readonly TestDb store = new();

    public void Dispose() => store.Dispose();

    [Fact]
    public void Only_the_selected_pieces_go_to_the_model_provider_when_some_are_selected()
    {
        var shirt = Wardrobe.Piece("Blue shirt", "shirt");
        var jeans = Wardrobe.Piece("Jeans", "jeans");
        var retired = Wardrobe.Piece("Old coat", "coat");
        retired.Status = GarmentStatus.Archived;
        var all = new[] { shirt, jeans, retired }.AsQueryable();

        Assert.Equal([shirt], StylistService.SharedWithModel(all, [shirt.Id, retired.Id]));
        Assert.Equal([shirt, jeans], StylistService.SharedWithModel(all, []));
    }

    [Theory]
    [InlineData("trail running", "running")]
    [InlineData("Trail run", "running")]
    [InlineData("mountain bike trail", "cycling")]
    [InlineData("trail hike", "hiking")]
    [InlineData("hiking", "hiking")]
    public void The_most_specific_activity_wins(string said, string key) => Assert.Equal(key, Occasions.ActivityKey(said));

    [Fact]
    public void A_pinned_layer_and_coat_stay_in_the_look_whatever_the_weather()
    {
        var tee = Wardrobe.Piece("Tee", "t-shirt");
        var jeans = Wardrobe.Piece("Jeans", "jeans");
        var trainers = Wardrobe.Piece("Trainers", "sneakers");
        var cardigan = Wardrobe.Piece("Cardigan", "cardigan");
        var coat = Wardrobe.Piece("Rain jacket", "rain jacket");
        var hot = new WeatherContext(30, 22, 0, 5, "Sunny", true, "Test forecast");

        var look = StyleEngine.Suggest([tee, jeans, trainers, cardigan, coat], new StyleRequest("casual", hot, [cardigan.Id, coat.Id], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.GarmentId == cardigan.Id && p.Slot == "layer");
        Assert.Contains(look.Pieces, p => p.GarmentId == coat.Id && p.Slot == "outerwear");
    }

    [Fact]
    public void A_look_that_drops_a_kept_piece_is_not_one_swap_away()
    {
        var shirt = Wardrobe.Piece("Shirt", "shirt");
        var other = Wardrobe.Piece("Other shirt", "shirt");
        var jeans = Wardrobe.Piece("Jeans", "jeans");
        var coat = Wardrobe.Piece("Coat", "coat");
        var wardrobe = new[] { shirt, other, jeans, coat };
        var current = new HashSet<Guid> { shirt.Id, jeans.Id, coat.Id };
        LookPiece P(Garment g) => new(g.Id, Slots.ForCategory(g.Category), g.Name, "");

        var withoutCoat = new Look("a", [P(other), P(jeans)], 1, [], []);
        var full = new Look("b", [P(other), P(jeans), P(coat)], 1, [], []);

        Assert.Null(OutfitService.SwapIn(withoutCoat, current, shirt, wardrobe));
        Assert.Equal(other.Id, OutfitService.SwapIn(full, current, shirt, wardrobe)?.GarmentId);
    }

    [Fact]
    public void Last_worn_falls_back_to_the_newest_remaining_wear_or_clears()
    {
        var shirt = Guid.NewGuid();
        var events = new[]
        {
            new WearEvent { Date = new DateOnly(2026, 3, 1), Items = [new WornItem { GarmentId = shirt }] },
            new WearEvent { Date = new DateOnly(2026, 3, 9), Items = [new WornItem { GarmentId = Guid.NewGuid() }] },
            new WearEvent { Date = new DateOnly(2026, 2, 1), Items = [new WornItem { GarmentId = shirt }] },
        };

        Assert.Equal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), OutfitService.LastWorn(shirt, events));
        Assert.Null(OutfitService.LastWorn(Guid.NewGuid(), events));
    }

    [Fact]
    public async Task Deleting_the_latest_wear_moves_last_worn_back()
    {
        var me = Guid.NewGuid();
        var shirt = Wardrobe.Piece("Shirt", "shirt", owner: me);
        shirt.WearCount = 2;
        shirt.LastWornAt = new DateTimeOffset(2026, 3, 9, 0, 0, 0, TimeSpan.Zero);
        var older = new WearEvent { OwnerId = me, Date = new DateOnly(2026, 3, 1), Items = [new WornItem { GarmentId = shirt.Id }] };
        var latest = new WearEvent { OwnerId = me, Date = new DateOnly(2026, 3, 9), Items = [new WornItem { GarmentId = shirt.Id }] };
        using (var db = store.Open(me))
        {
            db.Garments.Add(shirt);
            db.WearEvents.AddRange(older, latest);
            await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        using (var db = store.Open(me)) await new OutfitService(db, new CurrentAccount { Id = me }, Links.None, null!).DeleteWearAsync(latest.Id);
        using (var db = store.Open(me))
        {
            var after = db.Garments.Single(g => g.Id == shirt.Id);
            Assert.Equal(new DateTimeOffset(2026, 3, 1, 0, 0, 0, TimeSpan.Zero), after.LastWornAt);
            Assert.Equal(1, after.WearCount);
        }
    }

    [Fact]
    public void The_trip_day_follows_the_clock_at_the_destination()
    {
        var trip = new Trip
        {
            StartDate = new DateOnly(2026, 4, 10),
            EndDate = new DateOnly(2026, 4, 13),
            Stops = [new TripStop { Place = "Tokyo", Days = 4, Latitude = 35.7, Longitude = 139.7 }],
        };
        // 20:00 in London on the 9th is already 04:00 on the 10th in Tokyo.
        var now = new DateTimeOffset(2026, 4, 9, 19, 0, 0, TimeSpan.Zero);

        var here = WeatherService.TripToday([trip], now, new DateOnly(2026, 4, 9));

        Assert.Equal(new DateOnly(2026, 4, 10), here?.Date);
        Assert.Null(WeatherService.TripToday([trip], now.AddHours(-12), new DateOnly(2026, 4, 9)));
    }

    [Fact]
    public void A_stored_time_zone_beats_the_longitude_estimate()
    {
        // Kiritimati sits at 157°W but keeps UTC+14, so longitude alone would put it a whole day behind.
        var stop = new TripStop { Place = "Kiritimati", Days = 3, Latitude = 1.87, Longitude = -157.4, TimeZone = "Pacific/Kiritimati" };
        var trip = new Trip { StartDate = new DateOnly(2026, 4, 10), EndDate = new DateOnly(2026, 4, 12), Stops = [stop] };
        var now = new DateTimeOffset(2026, 4, 10, 12, 0, 0, TimeSpan.Zero);

        Assert.Equal(new DateOnly(2026, 4, 11), WeatherService.StopDate(stop, now));
        Assert.Equal(new DateOnly(2026, 4, 11), WeatherService.TripToday([trip], now, new DateOnly(2026, 4, 10))?.Date);

        stop.TimeZone = null;
        Assert.Equal(new DateOnly(2026, 4, 10), WeatherService.StopDate(stop, now));
    }

    [Fact]
    public void Pinned_kit_pieces_stay_on_a_warm_dry_hike()
    {
        var boots = Wardrobe.Piece("Hiking boots", "hiking boots");
        var tee = Wardrobe.Piece("Wicking tee", "t-shirt");
        tee.Name = "Hiking tee";
        var trousers = Wardrobe.Piece("Hiking trousers", "trousers");
        var fleece = Wardrobe.Piece("Fleece", "fleece");
        var shell = Wardrobe.Piece("Rain shell", "rain jacket");
        var watch = Wardrobe.Piece("Watch", "watch");
        var hot = new WeatherContext(28, 18, 0, 5, "Sunny", true, "Test forecast");
        var wardrobe = new[] { boots, tee, trousers, fleece, shell, watch };

        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("hiking", hot, [fleece.Id, shell.Id, watch.Id], 0, 1), null, [], NoneDismissed).First();

        Assert.Contains(fleece.Id, look.Pieces.Select(p => p.GarmentId));
        Assert.Contains(shell.Id, look.Pieces.Select(p => p.GarmentId));
        Assert.Contains(watch.Id, look.Pieces.Select(p => p.GarmentId));
    }

    [Fact]
    public void Two_pinned_pieces_for_one_slot_both_stay()
    {
        var tee = Wardrobe.Piece("Tee", "t-shirt");
        var shirt = Wardrobe.Piece("Shirt", "shirt");
        var jeans = Wardrobe.Piece("Jeans", "jeans");
        var trainers = Wardrobe.Piece("Trainers", "sneakers");

        var look = StyleEngine.Suggest([tee, shirt, jeans, trainers], new StyleRequest("casual", Wardrobe.Mild, [tee.Id, shirt.Id], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(tee.Id, look.Pieces.Select(p => p.GarmentId));
        Assert.Contains(shirt.Id, look.Pieces.Select(p => p.GarmentId));
    }

    [Fact]
    public async Task An_empty_dress_code_clears_the_old_one()
    {
        var me = Guid.NewGuid();
        TripService Trips(CloakroomDb db) => new(db, new CurrentAccount { Id = me }, null!, null!, Links.None);
        Guid id;
        using (var db = store.Open(me))
            id = (await Trips(db).CreateAsync(new TripInput("Party", "Lisbon", new DateOnly(2026, 6, 1), null, ["wedding"], "black tie", null, null, null, null, null))).Id;

        using (var db = store.Open(me))
            await Trips(db).UpdateAsync(id, new TripInput(null, null, null, null, null, "", null, null, null, null, null));

        using (var db = store.Open(me)) Assert.Null(db.Trips.Single(t => t.Id == id).DressCode);
    }
}
