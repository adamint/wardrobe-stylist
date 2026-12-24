using Microsoft.Extensions.Logging.Abstractions;

namespace Cloakroom.Tests;

public class PlaceQueryTests
{
    private static PlaceCandidate City(string name, string region, string country, string code, long population, string feature = "PPL") =>
        new(name, region, country, code, 1, 2, "UTC", population, feature);

    // What Open-Meteo returns for "Washington": the state capital first is what broke "Washington DC" before.
    private static readonly PlaceCandidate[] Washingtons =
    [
        City("Washington", "England", "United Kingdom", "GB", 53_000),
        City("Washington", "District of Columbia", "United States", "US", 689_545, "PPLC"),
        City("Washington", "North Carolina", "United States", "US", 9_700),
        City("Washington", "Pennsylvania", "United States", "US", 13_000),
    ];

    [Theory]
    [InlineData("Washington DC", "Washington", "dc")]
    [InlineData("Washington, D.C.", "Washington", "dc")]
    [InlineData("washington d.c.", "Washington", "dc")]
    [InlineData("DC", "Washington", "dc")]
    [InlineData("NYC", "New York", "ny")]
    [InlineData("Portland OR", "Portland", "or")]
    [InlineData("Portland, OR", "Portland", "or")]
    [InlineData("Paris, France", "Paris", "france")]
    public void Typed_places_split_into_a_city_and_what_picks_between_matches(string typed, string city, string qualifier)
    {
        var first = PlaceQueries.Parse(typed)[0];

        Assert.Equal(city, first.City);
        Assert.Equal([qualifier], first.Qualifiers);
    }

    [Fact]
    public void A_city_with_no_comma_is_searched_whole_first_then_with_its_last_word_as_a_country()
    {
        var attempts = PlaceQueries.Parse("Paris France");

        Assert.Equal(("Paris France", 0), (attempts[0].City, attempts[0].Qualifiers.Count));
        Assert.Contains(attempts, a => a.City == "Paris" && a.Qualifiers.SequenceEqual(["france"]));
        Assert.Empty(PlaceQueries.Parse("  ,. "));
    }

    [Theory]
    [InlineData("Washington DC")]
    [InlineData("Washington, D.C.")]
    public void Washington_DC_ranks_the_district_first_and_alone(string typed)
    {
        var ranked = PlaceQueries.Rank(Washingtons, PlaceQueries.Parse(typed)[0]);

        var only = Assert.Single(ranked);
        Assert.Equal("Washington, District of Columbia, US", only.Label);
    }

    [Fact]
    public void Without_a_qualifier_the_capital_and_bigger_places_come_first()
    {
        var ranked = PlaceQueries.Rank(Washingtons, PlaceQueries.Parse("Washington")[0]);

        Assert.Equal(["District of Columbia", "England", "Pennsylvania", "North Carolina"], ranked.Select(p => p.Region));
    }

    [Fact]
    public void A_qualifier_that_matches_nothing_keeps_every_match()
    {
        Assert.Equal(4, PlaceQueries.Rank(Washingtons, new PlaceQuery("Washington", ["atlantis"])).Count);
    }

    [Theory]
    [InlineData("us", "United States", "US", "Ohio", true)]
    [InlineData("usa", "United States", "US", "Ohio", true)]
    [InlineData("uk", "United Kingdom", "GB", "England", true)]
    [InlineData("or", "United States", "US", "Oregon", true)]
    [InlineData("or", "United States", "US", "Maine", false)]
    [InlineData("ile de france", "France", "FR", "Île-de-France Region", true)]
    public void Qualifiers_match_states_countries_codes_and_regions(string qualifier, string country, string code, string region, bool matches) =>
        Assert.Equal(matches, PlaceQueries.Matches(City("X", region, country, code, 1), qualifier));

    [Theory]
    [InlineData(38.9, -77.0, true)]
    [InlineData(null, -77.0, false)]
    [InlineData(91.0, 0.0, false)]
    [InlineData(0.0, 181.0, false)]
    [InlineData(double.NaN, 0.0, false)]
    public void Coordinates_must_be_on_the_globe(double? lat, double? lon, bool valid) =>
        Assert.Equal(valid, PlaceQueries.ValidCoordinates(lat, lon));
}

public class PlaceSearchTests
{
    private const string Washingtons = """
        {"results":[
          {"name":"Washington","admin1":"England","country":"United Kingdom","country_code":"GB","latitude":54.9,"longitude":-1.5,"timezone":"Europe/London","population":53000,"feature_code":"PPL"},
          {"name":"Washington","admin1":"District of Columbia","country":"United States","country_code":"US","latitude":38.9,"longitude":-77.04,"timezone":"America/New_York","population":689545,"feature_code":"PPLC"}
        ]}
        """;

    private static PlaceSearch Search(FakeHandler handler) => new(new FakeHttpFactory(handler), NullLogger<PlaceSearch>.Instance);

    [Fact]
    public async Task Washington_DC_finds_the_district_by_searching_for_the_city_part()
    {
        var handler = new FakeHandler(_ => FakeHandler.Text(Washingtons, "application/json"));

        var found = await Search(handler).ResolveAsync("Washington DC", TestContext.Current.CancellationToken);

        Assert.Equal("Washington, District of Columbia, US", found?.Label);
        Assert.Equal("America/New_York", found?.TimeZone);
        Assert.Contains("name=Washington&", Assert.Single(handler.Seen).Request.RequestUri!.ToString() + "&");
    }

    [Fact]
    public async Task The_same_search_is_answered_from_the_cache()
    {
        var handler = new FakeHandler(_ => FakeHandler.Text(Washingtons, "application/json"));
        var search = Search(handler);

        await search.SearchAsync("Washington DC", TestContext.Current.CancellationToken);
        await search.SearchAsync("washington, d.c.", TestContext.Current.CancellationToken);

        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task A_place_that_doesnt_exist_finds_nothing_and_a_down_geocoder_says_so()
    {
        Assert.Null(await Search(new FakeHandler(_ => FakeHandler.Text("{}", "application/json"))).ResolveAsync("Nowhereville", TestContext.Current.CancellationToken));

        var down = await Assert.ThrowsAsync<ServiceException>(() => Search(new FakeHandler(_ => null)).SearchAsync("Lisbon", TestContext.Current.CancellationToken));
        Assert.Equal(503, down.Status);
    }
}

public class InputLimitTests
{
    private static readonly DateOnly Today = new(2026, 12, 23);

    private static TripInput Trip(DateOnly? start = null, DateOnly? end = null, List<StopInput>? stops = null) =>
        new("Away", null, start, end, null, null, null, null, null, null, stops);

    [Fact]
    public void Trip_dates_and_places_are_checked_before_saving()
    {
        Assert.Throws<ServiceException>(() => TripService.Validate(Trip(Today, Today.AddDays(-1)), Today));
        Assert.Throws<ServiceException>(() => TripService.Validate(Trip(Today.AddYears(4)), Today));
        Assert.Throws<ServiceException>(() => TripService.Validate(Trip(Today.AddYears(-6)), Today));
        Assert.Throws<ServiceException>(() => TripService.Validate(Trip(stops: [new("Lisbon", 61, null)]), Today));
        Assert.Throws<ServiceException>(() => TripService.Validate(Trip(stops: [new("Lisbon", 2, null, Latitude: 38.7)]), Today));
        Assert.Throws<ServiceException>(() => TripService.Validate(Trip(stops: [new(new string('x', 201), 2, null)]), Today));

        TripService.Validate(Trip(Today.AddDays(10), Today.AddDays(12), [new("Lisbon", 3, null, "Lisbon, Lisbon, PT", 38.7, -9.1, "Europe/Lisbon")]), Today);
    }

    [Fact]
    public void An_old_trip_keeps_saving_when_its_start_date_isnt_changed()
    {
        var old = Today.AddYears(-7);

        TripService.Validate(Trip(old), Today, current: old);
    }

    [Fact]
    public async Task A_typed_place_that_cant_be_found_is_refused_with_a_way_forward()
    {
        using var store = new TestDb();
        var me = Guid.NewGuid();
        await using var db = store.Open(me);
        var weather = new WeatherService(new FakeHttpFactory(new FakeHandler(_ => FakeHandler.Text("{}", "application/json"))), db, new CurrentAccount { Id = me }, NullLogger<WeatherService>.Instance);
        var trips = new TripService(db, new CurrentAccount { Id = me }, null!, weather, Links.None);

        var error = await Assert.ThrowsAsync<ServiceException>(() => trips.CreateAsync(Trip(Today.AddDays(30), stops: [new("Nowhereville", 2, null)])));

        Assert.Equal("Couldn't find \"Nowhereville\". Pick a place from the list.", error.Message);
    }

    [Fact]
    public async Task A_typed_place_is_saved_with_its_coordinates()
    {
        using var store = new TestDb();
        var me = Guid.NewGuid();
        Guid id;
        await using (var db = store.Open(me))
            id = (await new TripService(db, new CurrentAccount { Id = me }, null!, AnyPlace.Weather(db, me), Links.None)
                .CreateAsync(Trip(Today.AddDays(30), stops: [new("Lisbon", 2, null)]))).Id;

        await using (var db = store.Open(me))
        {
            var stop = Assert.Single(db.Trips.Single(t => t.Id == id).Stops);
            Assert.Equal((38.72, "Europe/Lisbon"), (stop.Latitude, stop.TimeZone));
        }
    }

    [Fact]
    public void Garment_and_outfit_text_has_a_length_limit()
    {
        GarmentPatch Patch(string? name = null, string? size = null, string? brand = null) =>
            new(name, null, null, null, null, null, null, brand, null, size, null, null, null, null);

        Assert.Null(GarmentLimits.Check(Patch("Navy blazer", "40R", "Suitsupply")));
        Assert.NotNull(GarmentLimits.Check(Patch(name: new string('x', 201))));
        Assert.NotNull(GarmentLimits.Check(Patch(size: new string('x', 41))));
        Assert.NotNull(GarmentLimits.Check(Patch(brand: new string('x', 101))));

        Assert.Throws<ServiceException>(() => OutfitService.CheckText(new OutfitInput(new string('x', 201), null, null, null, null, null, null)));
        OutfitService.CheckText(new OutfitInput("Weekend", "casual", null, null, "Notes", null, null));
    }

    [Fact]
    public void A_packing_list_quantity_outside_1_to_99_is_refused_instead_of_dropped()
    {
        var list = new PackingList { Name = "Gym" };

        Assert.Throws<ServiceException>(() => PackingLists.ApplyItems(list, [new(null, "Socks", 0, null, null)]));
        Assert.Throws<ServiceException>(() => PackingLists.ApplyItems(list, [new(null, "Socks", 100, null, null)]));
        PackingLists.ApplyItems(list, [new(null, "Socks", 4, null, null)]);
        Assert.Equal(4, Assert.Single(list.Items).Quantity);
    }
}
