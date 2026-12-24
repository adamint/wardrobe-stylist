using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

public class TripWeatherTests
{
    private static readonly DateOnly Today = new(2026, 6, 1);

    [Theory]
    [InlineData(0, true)]
    [InlineData(15, true)]
    [InlineData(16, false)]
    [InlineData(-1, false)]
    public void Forecast_range_covers_today_and_the_next_fifteen_days(int offset, bool expected) =>
        Assert.Equal(expected, TripWeather.InForecastRange(Today.AddDays(offset), Today));

    [Theory]
    [InlineData(2027, 6, 25, "Typical for late June")]
    [InlineData(2027, 3, 4, "Typical for early March")]
    [InlineData(2027, 11, 15, "Typical for mid November")]
    public void Days_beyond_the_forecast_are_labeled_by_time_of_year(int y, int m, int d, string expected) =>
        Assert.Equal(expected, TripWeather.Label(new DateOnly(y, m, d), false));

    [Fact]
    public void Forecast_days_say_forecast() => Assert.Equal("Forecast", TripWeather.Label(new DateOnly(2027, 6, 25), true));

    [Fact]
    public void Refresh_only_when_a_typical_day_has_come_into_range()
    {
        var trip = new Trip
        {
            Days =
            [
                new TripDay { Day = 1, Date = Today.AddDays(14), IsForecast = true, High = 20, Low = 12 },
                new TripDay { Day = 2, Date = Today.AddDays(20), IsForecast = false },
            ],
        };
        Assert.False(TripWeather.NeedsRefresh(trip, Today));

        // Five days later, day 2 is inside the 16-day window but still holds typical weather.
        Assert.True(TripWeather.NeedsRefresh(trip, Today.AddDays(5)));
    }

    [Fact]
    public void A_forecast_day_saved_before_highs_and_lows_existed_is_refreshed()
    {
        var trip = new Trip { Days = [new TripDay { Day = 1, Date = Today.AddDays(2), IsForecast = true }] };
        Assert.True(TripWeather.NeedsRefresh(trip, Today));
        trip.Days[0].High = 18;
        Assert.False(TripWeather.NeedsRefresh(trip, Today));
    }
}

public class PackingListTests
{
    private static PackingList Beach(params PackingListItem[] items) => new() { Name = "Beach weekend", Items = items.ToList() };

    private static Trip Trip(params TripEntry[] entries) => new() { Name = "Trip", Activities = ["swimming or beach"], Entries = entries.ToList() };

    [Fact]
    public void Applying_a_list_adds_new_lines_once_and_claims_matching_generated_ones()
    {
        var trip = Trip(
            new TripEntry { Kind = "checklist", Label = "Sunscreen" },
            new TripEntry { Kind = "checklist", Label = "Socks" });
        var list = Beach(
            new PackingListItem { Label = "sunscreen", Order = 0 },
            new PackingListItem { Label = "Socks", Quantity = 5, Order = 1 },
            new PackingListItem { Label = "Snorkel", Quantity = 2, Order = 2 },
            new PackingListItem { Label = "Snorkel", Order = 3 });

        var result = PackingLists.Merge(trip, list, new Dictionary<Guid, string>());

        Assert.Equal(new MergeResult(1, 3, 0), result);
        // The generated "Socks" takes the list's quantity, so a refresh keeps five pairs.
        Assert.Equal(["Sunscreen", "Socks ×5", "Snorkel ×2"], trip.Entries.Select(e => e.Label));
        // Manual lines are what regeneration keeps, so everything the list asked for survives a refresh.
        Assert.All(trip.Entries, e => Assert.True(e.Manual));
        Assert.Equal("From your Beach weekend list.", trip.Entries[2].Reason);
        // A generated line the list claimed says where it came from too, instead of "added by you".
        Assert.Equal("From your Beach weekend list.", trip.Entries[1].Reason);

        var again = PackingLists.Merge(trip, list, new Dictionary<Guid, string>());
        Assert.Equal(0, again.Added);
        Assert.Equal(3, trip.Entries.Count);
    }

    [Fact]
    public void Items_for_other_activities_are_skipped()
    {
        var trip = Trip();
        var list = Beach(
            new PackingListItem { Label = "Goggles", Activity = "skiing" },
            new PackingListItem { Label = "Beach towel", Activity = "swimming" },
            new PackingListItem { Label = "Charger" });

        var result = PackingLists.Merge(trip, list, new Dictionary<Guid, string>());

        Assert.Equal(new MergeResult(2, 0, 1), result);
        Assert.Equal(["Beach towel", "Charger"], trip.Entries.Select(e => e.Label).Order());
    }

    [Fact]
    public void A_kept_line_with_a_quantity_stops_regeneration_adding_it_bare()
    {
        var kept = TripService.KeptLabels([new TripEntry { Kind = "checklist", Label = "Socks ×5", Manual = true }]);

        Assert.Contains("socks", kept);
    }

    [Fact]
    public void A_larger_quantity_already_on_the_trip_is_kept()
    {
        var trip = Trip(new TripEntry { Kind = "checklist", Label = "Socks ×7" });
        PackingLists.Merge(trip, Beach(new PackingListItem { Label = "Socks", Quantity = 5 }), new Dictionary<Guid, string>());

        Assert.Equal("Socks ×7", Assert.Single(trip.Entries).Label);
    }

    [Fact]
    public void A_trip_without_activities_takes_only_untagged_items()
    {
        var trip = new Trip { Name = "Trip", Stops = [new TripStop { Place = "Lisbon" }] };
        var list = Beach(
            new PackingListItem { Label = "Goggles", Activity = "skiing" },
            new PackingListItem { Label = "Charger" });

        var result = PackingLists.Merge(trip, list, new Dictionary<Guid, string>());

        Assert.Equal(new MergeResult(1, 0, 1), result);
        Assert.Equal(["Charger"], trip.Entries.Select(e => e.Label));
    }

    [Fact]
    public void Activities_at_any_stop_count()
    {
        var trip = new Trip { Name = "Trip", Stops = [new TripStop { Place = "Lisbon" }, new TripStop { Place = "Chamonix", Activities = ["skiing"] }] };
        PackingLists.Merge(trip, Beach(new PackingListItem { Label = "Goggles", Activity = "ski" }), new Dictionary<Guid, string>());

        Assert.Equal(["Goggles"], trip.Entries.Select(e => e.Label));
    }

    [Fact]
    public void Wardrobe_pieces_on_a_list_are_packed_once_and_missing_ones_become_plain_lines()
    {
        var sandals = Guid.NewGuid();
        var gone = Guid.NewGuid();
        var trip = Trip(new TripEntry { Kind = "outfit", Label = "Sandals", GarmentId = sandals, Day = 1 });
        var list = Beach(
            new PackingListItem { Label = "Old sandals name", GarmentId = sandals },
            new PackingListItem { Label = "Straw hat", GarmentId = gone });

        PackingLists.Merge(trip, list, new Dictionary<Guid, string> { [sandals] = "Leather sandals" });

        var packed = Assert.Single(trip.Entries, e => e.Kind == "garment");
        Assert.Equal(("Leather sandals", true, true), (packed.Label, packed.Pinned, packed.Manual));
        Assert.Contains(trip.Entries, e => e.Kind == "checklist" && e.Label == "Straw hat" && e.GarmentId is null);

        PackingLists.Merge(trip, list, new Dictionary<Guid, string> { [sandals] = "Leather sandals" });
        Assert.Single(trip.Entries, e => e.Kind == "garment");
    }

    [Fact]
    public void Saving_a_trip_as_a_list_keeps_each_packable_line_once()
    {
        var shirt = Guid.NewGuid();
        var trip = Trip(
            new TripEntry { Kind = "outfit", Label = "Linen shirt", GarmentId = shirt, Day = 1 },
            new TripEntry { Kind = "garment", Label = "Linen shirt", GarmentId = shirt },
            new TripEntry { Kind = "checklist", Label = "Socks ×4" },
            new TripEntry { Kind = "checklist", Label = "socks", Manual = true },
            new TripEntry { Kind = "missing", Label = "Wetsuit" },
            new TripEntry { Kind = "checklist", Label = "Phone charger" });

        var items = PackingLists.FromTrip(trip);

        Assert.Equal(["Linen shirt", "Socks", "Phone charger"], items.Select(i => i.Label));
        Assert.Equal(shirt, items[0].GarmentId);
        Assert.Equal(4, items[1].Quantity);
        Assert.Equal([0, 1, 2], items.Select(i => i.Order));
    }

    [Theory]
    [InlineData("Socks ×5", "Socks", 5)]
    [InlineData("Socks x 3", "Socks", 3)]
    [InlineData("T-shirts (4)", "T-shirts", 4)]
    [InlineData("Box12", "Box12", null)]
    [InlineData("Sunscreen", "Sunscreen", null)]
    public void Quantities_are_read_from_trip_lines(string line, string label, int? quantity) =>
        Assert.Equal((label, quantity), PackingLists.SplitLabel(line));

    [Fact]
    public void Editing_items_updates_in_place_and_drops_duplicates()
    {
        var list = Beach(new PackingListItem { Label = "Towel" }, new PackingListItem { Label = "Hat" });
        var towel = list.Items[0];

        PackingLists.ApplyItems(list,
        [
            new PackingListItemInput(towel.Id, "Beach towel", 2, "Swimming", null),
            new PackingListItemInput(null, "beach towel", null, " swimming ", null),
            new PackingListItemInput(null, "Book", null, " ", null),
            new PackingListItemInput(null, "  ", null, null, null),
        ]);

        Assert.Equal(["Beach towel", "Book"], list.Items.Select(i => i.Label));
        Assert.Same(towel, list.Items[0]);
        Assert.Equal((2, "swimming"), (towel.Quantity, towel.Activity));
        Assert.Equal((null, null), (list.Items[1].Quantity, list.Items[1].Activity));
    }

    [Fact]
    public void The_same_item_for_different_activities_stays_as_separate_rows()
    {
        var list = Beach();

        PackingLists.ApplyItems(list,
        [
            new PackingListItemInput(null, "Sunscreen", null, "hiking", null),
            new PackingListItemInput(null, "Sunscreen", null, "swimming or beach", null),
            new PackingListItemInput(null, "sunscreen", null, null, null),
            new PackingListItemInput(null, "Sunscreen", null, "Hiking", null),
        ]);

        Assert.Equal([("Sunscreen", "hiking"), ("Sunscreen", "swimming or beach"), ("sunscreen", null)],
            list.Items.Select(i => (i.Label, i.Activity)));
    }

    [Fact]
    public async Task Lists_save_from_one_trip_and_apply_to_another_for_their_owner_only()
    {
        using var store = new TestDb();
        var owner = Guid.NewGuid();
        Guid tripA, tripB, listId;
        using (var db = store.Open(owner))
        {
            var a = Trip(new TripEntry { Kind = "checklist", Label = "Passport" }, new TripEntry { Kind = "checklist", Label = "Adapter", Manual = true });
            var b = Trip(new TripEntry { Kind = "checklist", Label = "passport" });
            db.Trips.AddRange(a, b);
            await db.SaveChangesAsync();
            (tripA, tripB) = (a.Id, b.Id);
        }

        using (var db = store.Open(owner))
        {
            var lists = Service(db, owner);
            var saved = await lists.SaveFromTripAsync(tripA, new SaveAsListInput(" Work travel "));
            listId = (Guid)saved.GetType().GetProperty("Id")!.GetValue(saved)!;
        }

        using (var db = store.Open(owner))
        {
            var applied = await Service(db, owner).ApplyAsync(tripB, listId);
            Assert.Equal(1, (int)applied.GetType().GetProperty("Added")!.GetValue(applied)!);
            var b = await db.Trips.AsNoTracking().SingleAsync(t => t.Id == tripB);
            Assert.Equal(["passport", "Adapter"], b.Entries.Select(e => e.Label));
            Assert.Equal("Work travel", (await db.Set<PackingList>().SingleAsync()).Name);
        }

        using (var db = store.Open(Guid.NewGuid()))
        {
            var error = await Assert.ThrowsAsync<ServiceException>(() => Service(db, db.CurrentOwnerId).GetAsync(listId));
            Assert.Equal(404, error.Status);
        }
    }

    [Fact]
    public void A_list_line_for_something_to_buy_turns_it_into_one_checklist_line()
    {
        var trip = Trip(new TripEntry { Kind = "missing", Label = "Running shoes", Day = 2, Event = "Running", Reason = "For running in Lisbon." });

        var result = PackingLists.Merge(trip, Beach(new PackingListItem { Label = "running shoes" }), new Dictionary<Guid, string>());

        Assert.Equal(1, result.Duplicates);
        var line = Assert.Single(trip.Entries);
        Assert.Equal(("checklist", "Running shoes", true, "From your Beach weekend list."), (line.Kind, line.Label, line.Manual, line.Reason));
    }

    [Fact]
    public void Duplicate_pack_lines_fold_into_the_wardrobe_piece_and_keep_what_was_ticked()
    {
        var shoes = Guid.NewGuid();
        var otherTee = Guid.NewGuid();
        var tee = Guid.NewGuid();
        var trip = Trip(
            new TripEntry { Kind = "garment", Label = "Running shoes", GarmentId = shoes },
            new TripEntry { Kind = "checklist", Label = "Running shoes", Manual = true, Packed = true, Reason = "From your Gym list." },
            new TripEntry { Kind = "checklist", Label = "Socks" },
            new TripEntry { Kind = "checklist", Label = "socks ×4", Manual = true },
            new TripEntry { Kind = "garment", Label = "White tee", GarmentId = tee },
            new TripEntry { Kind = "garment", Label = "White tee", GarmentId = otherTee });

        Assert.True(PackingLists.Dedupe(trip));

        Assert.Equal(["Running shoes", "Socks ×4", "White tee", "White tee"], trip.Entries.Select(e => e.Label));
        var merged = trip.Entries[0];
        Assert.Equal((shoes, true, true, "From your Gym list."), (merged.GarmentId!.Value, merged.Packed, merged.Manual, merged.Reason));
        Assert.False(PackingLists.Dedupe(trip));
    }

    private static PackingListService Service(CloakroomDb db, Guid owner)
    {
        var current = new CurrentAccount { Id = owner };
        return new PackingListService(db, current, new TripService(db, current, null!, null!, Links.None));
    }
}
