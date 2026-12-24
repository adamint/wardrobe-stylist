namespace Cloakroom.Tests;

public class TripPlanningTests
{
    private static List<TripService.PlannedDay> Days(Trip trip)
    {
        var days = new List<TripService.PlannedDay>();
        var n = 0;
        for (var i = 0; i < trip.Stops.Count; i++)
        {
            var stop = trip.Stops[i];
            for (var d = 0; d < stop.Days; d++)
            {
                n++;
                days.Add(new TripService.PlannedDay(n, trip.StartDate.AddDays(n - 1), stop, i, d == 0, d == stop.Days - 1, Wardrobe.Mild));
            }
        }
        return days;
    }

    private static Trip TwoStops() => new()
    {
        Name = "Test", Destination = "Seattle", StartDate = new DateOnly(2026, 6, 1),
        Stops =
        [
            new TripStop { Place = "Seattle", Days = 3, Activities = ["hiking", "dinners out"] },
            new TripStop { Place = "Portland", Days = 2, Activities = ["sightseeing"] },
        ],
    };

    [Fact]
    public void Specialty_activity_lands_on_the_first_full_day_at_its_stop()
    {
        var events = TripService.PlanEvents(TwoStops(), Days(TwoStops()));

        var hike = Assert.Single(events, e => e.Occasion == "hiking");
        Assert.True(hike.Activity);
        Assert.Equal(2, hike.Day.Day);
        Assert.Equal("Seattle", hike.Day.Stop.Place);
    }

    [Fact]
    public void Dinner_is_planned_mid_stay_not_on_the_travel_day()
    {
        var events = TripService.PlanEvents(TwoStops(), Days(TwoStops()));

        var dinner = Assert.Single(events, e => e.Occasion == "dinner-party");
        Assert.Equal("Seattle", dinner.Day.Stop.Place);
        Assert.NotEqual(1, dinner.Day.Day);
    }

    [Fact]
    public void Every_day_gets_a_daytime_outfit_and_events_are_in_order()
    {
        var trip = TwoStops();
        var events = TripService.PlanEvents(trip, Days(trip));

        Assert.Equal(Enumerable.Range(1, 5), events.Where(e => !e.Activity && e.Occasion != "dinner-party").Select(e => e.Day.Day));
        Assert.Equal(events.Select(e => e.Day.Day).Order(), events.Select(e => e.Day.Day));
        Assert.Equal("Travel to Portland", events.Single(e => e.Day.Day == 4 && !e.Activity).Label);
    }

    [Fact]
    public void Questions_start_with_places_then_dates_then_each_stop()
    {
        var trip = new Trip { Name = "New" };
        Assert.Contains("stops", Field(TripService.NextQuestion(trip)));

        trip.Stops = [new TripStop { Place = "Lisbon", Days = 4 }];
        Assert.Contains("startDate", Field(TripService.NextQuestion(trip)));

        trip.StartDate = new DateOnly(2026, 6, 1);
        Assert.Contains("activities", Field(TripService.NextQuestion(trip)));
    }

    [Fact]
    public void Laundry_trip_still_dresses_every_day_and_rewears_after_the_first_few()
    {
        var trip = new Trip
        {
            Name = "Long", Destination = "A", StartDate = new DateOnly(2026, 6, 1), Laundry = true,
            Stops = [new TripStop { Place = "A", Days = 5, Activities = ["sightseeing"] }, new TripStop { Place = "B", Days = 3, Activities = ["sightseeing"] }],
        };
        var daytime = TripService.PlanEvents(trip, Days(trip)).Where(e => !e.Activity && e.Occasion != "dinner-party").ToList();

        Assert.Equal(Enumerable.Range(1, 8), daytime.Select(e => e.Day.Day));
        Assert.Equal("Travel to B", daytime.Single(e => e.Day.Day == 6).Label);
        Assert.Equal(Enumerable.Range(5, 4), daytime.Where(e => e.Rewear).Select(e => e.Day.Day));

        trip.Laundry = false;
        Assert.DoesNotContain(TripService.PlanEvents(trip, Days(trip)), e => e.Rewear);
    }

    [Theory]
    [InlineData(null, "laundry")]
    [InlineData(false, "")]
    [InlineData(true, "")]
    public void Laundry_is_asked_until_answered_and_no_counts_as_an_answer(bool? laundry, string expected)
    {
        var trip = new Trip
        {
            Name = "Long", StartDate = new DateOnly(2026, 6, 1), Walking = "some", Luggage = "carry-on", DressCode = "casual", Laundry = laundry,
            Stops = [new TripStop { Place = "Lisbon", Days = 6, Activities = ["sightseeing"] }],
        };

        Assert.Equal(expected, Field(TripService.NextQuestion(trip)));
    }

    [Fact]
    public void A_pinned_piece_keeps_its_slot_when_the_trip_is_regenerated()
    {
        Guid keptTop = Guid.NewGuid(), newTop = Guid.NewGuid(), newBottom = Guid.NewGuid(), keptDress = Guid.NewGuid();
        var slots = new Dictionary<Guid, string> { [keptTop] = "top", [newTop] = "top", [newBottom] = "bottom", [keptDress] = "dress" };
        var primary = new Dictionary<int, string> { [1] = "Travel day", [2] = "Daytime" };
        TripEntry Outfit(Guid id, int day, string? ev, bool pinned = false) => new() { Kind = "outfit", GarmentId = id, Day = day, Event = ev, Pinned = pinned };
        var keep = new List<TripEntry> { Outfit(keptTop, 1, "Travel day", pinned: true), Outfit(keptDress, 2, null, pinned: true) };
        var generated = new List<TripEntry>
        {
            Outfit(newTop, 1, "Travel day"), Outfit(newBottom, 1, "Travel day"),
            Outfit(newTop, 2, "Daytime"), Outfit(newBottom, 2, "Daytime"),
            Outfit(newTop, 2, "Hiking"),
        };

        var merged = TripService.WithoutKeptConflicts(keep, generated, slots, primary).ToList();

        // Day 1 keeps its own top. Day 2's dress, kept without an event, covers the main look's top and bottom but not the hike.
        Assert.Equal([(1, newBottom, "Travel day"), (2, newTop, "Hiking")], merged.Select(e => (e.Day!.Value, e.GarmentId!.Value, e.Event!)));
    }

    private static string Field(object? question) =>
        question?.GetType().GetProperty("field")?.GetValue(question) as string ?? "";
}
