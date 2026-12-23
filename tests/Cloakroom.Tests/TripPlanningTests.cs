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

    private static string Field(object? question) =>
        question?.GetType().GetProperty("field")?.GetValue(question) as string ?? "";
}
