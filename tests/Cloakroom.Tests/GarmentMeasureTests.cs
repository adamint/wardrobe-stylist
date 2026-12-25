using System.Text.Json;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class GarmentMeasureTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private static GarmentService Garments(CloakroomDb db) =>
        new(db, new CurrentAccount { Id = Adam }, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")),
            new JobQueue(new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()),
            Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance, null);

    private static Garment Piece(string category, string? size = null, params (string Name, string Value)[] measurements)
    {
        var g = Wardrobe.Piece(category, category, size: size, owner: Adam);
        g.Measurements = measurements.Select(m => new GarmentMeasurement { Name = m.Name, Value = m.Value }).ToList();
        return g;
    }

    [Fact]
    public void Every_known_category_has_its_own_entry()
    {
        foreach (var category in Slots.KnownCategories)
        {
            Assert.True(GarmentMeasures.ByCategory.TryGetValue(category, out var guide), $"No entry for {category}");
            Assert.False(string.IsNullOrWhiteSpace(guide.SizeMeaning), category);
            Assert.False(string.IsNullOrWhiteSpace(guide.SizeExample), category);
            Assert.All(guide.Required, r => Assert.Contains(r, guide.Names));
        }
    }

    [Theory]
    [InlineData("waxed rain jacket", "back length")]
    [InlineData("selvedge jeans", "inseam")]
    [InlineData("eyeglasses", "lens width")]
    [InlineData("mystery top layer", "chest")]
    public void Free_text_categories_resolve_to_the_nearest_kind(string category, string measured) =>
        Assert.Contains(measured, GarmentMeasures.For(category).Names);

    [Theory]
    [InlineData("coat", "40R", "size 40R (chest 40 in, regular length)")]
    [InlineData("jeans", "32x30", "size 32x30 (waist 32 in, inseam 30 in)")]
    [InlineData("shirt", "15.5/33", "size 15.5/33 (neck 15.5 in, sleeve 33 in)")]
    [InlineData("belt", "34", "size 34 (fits a 34 in waist)")]
    [InlineData("glasses", "52-18-145", "52-18-145 (52 mm lenses, 18 mm bridge, 145 mm temples)")]
    [InlineData("sneakers", "US 10.5 D", "shoe size US 10.5 D")]
    [InlineData("ring", "10", "ring size 10")]
    [InlineData("suit", "40R / 34", "size 40R / 34 (jacket chest 40 in, regular length; trousers waist 34 in)")]
    [InlineData("polo", "M", "size M")]
    public void Size_labels_read_in_the_category_s_own_terms(string category, string size, string expected) =>
        Assert.Equal(expected, GarmentMeasures.For(category).SizePhrase(size));

    [Fact]
    public void Missing_counts_only_kinds_that_need_measurements()
    {
        Assert.True(GarmentMeasures.Missing(Piece("pants", "32x30")));
        Assert.False(GarmentMeasures.Missing(Piece("pants", "32x30", ("inseam", "30 in"))));
        Assert.False(GarmentMeasures.Missing(Piece("sneakers")));
        Assert.False(GarmentMeasures.Missing(Piece("tights")));
        Assert.False(GarmentMeasures.Missing(Piece("glasses", "52-18-145")));
        Assert.True(GarmentMeasures.Missing(Piece("glasses")));
        Assert.False(GarmentMeasures.Missing(Piece("socks")));
    }

    [Fact]
    public void Replacing_keeps_where_an_unchanged_value_came_from()
    {
        List<GarmentMeasurement> current = [new() { Name = "length", Value = "29 in", Source = "listing" }, new() { Name = "chest", Value = "21 in", Source = "listing" }];
        var next = GarmentMeasures.Replace(current, [new() { Name = "Length", Value = " 29 in " }, new() { Name = "chest", Value = "22 in" }, new() { Name = "sleeve", Value = "" }]);
        Assert.Collection(next,
            m => { Assert.Equal("length", m.Name); Assert.Equal("listing", m.Source); },
            m => { Assert.Equal("22 in", m.Value); Assert.Null(m.Source); });
    }

    [Fact]
    public async Task Measurements_save_through_the_garment_update_and_show_on_the_garment()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var coat = Piece("coat", "40R");
        coat.Measurements = [new() { Name = "chest", Value = "22 in", Source = "listing" }];
        db.Garments.Add(coat);
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var service = Garments(db);

        await service.UpdateAsync(coat.Id, new GarmentPatch(null, null, null, null, null, null, null, null, null, null, null, null, null, null,
            Measurements: [new() { Name = "chest", Value = "22 in" }, new() { Name = "back length", Value = "33 in" }]));

        var detail = JsonSerializer.SerializeToElement(await service.DetailAsync(coat.Id), Web);
        var saved = detail.GetProperty("measurements").EnumerateArray().ToDictionary(m => m.GetProperty("name").GetString()!, m => m);
        Assert.Equal("listing", saved["chest"].GetProperty("source").GetString());
        Assert.Equal("33 in", saved["back length"].GetProperty("value").GetString());
        Assert.Contains("40R", detail.GetProperty("measureGuide").GetProperty("sizeMeaning").GetString());

        var list = JsonSerializer.SerializeToElement(await service.ListAsync(null, null, null, null, null, "measurements"), Web);
        Assert.Empty(list.EnumerateArray());
    }

    [Fact]
    public void Size_chart_reading_keeps_only_numbers_on_the_page()
    {
        const string chart = "Size | Chest | Length | Sleeve\nM | 21 | 29 | 25\nL | 22 | 30 | 25.5";
        var found = SizeChartReading.Parse(
            """{"measurements":[{"name":"Chest","value":"21 in"},{"name":"length","value":"29.5 in"},{"name":"sleeve","value":"25 in"},{"name":"hem","value":"20 in"}]}""",
            ["chest", "length", "sleeve"], chart);
        Assert.Equal(["chest", "sleeve"], found.Select(f => f.Name));
        Assert.All(found, f => Assert.Equal("listing", f.Source));
        Assert.Empty(SizeChartReading.Parse("not json", ["chest"], chart));
    }

    [Fact]
    public void Size_chart_tables_are_read_from_a_listing_page()
    {
        const string html = """
            <table><tr><td>Free shipping</td><td>Returns</td></tr></table>
            <table class="size-chart"><tr><th>Size</th><th>Chest</th><th>Length</th></tr>
            <tr><td>M</td><td>21&quot;</td><td>29</td></tr><tr><td>L</td><td>22</td><td>30</td></tr></table>
            """;
        Assert.Equal("Size | Chest | Length\nM | 21\" | 29\nL | 22 | 30", ListingParser.SizeChart(html));
        Assert.Null(ListingParser.SizeChart("<table><tr><td>Shipping</td></tr></table>"));
    }

    [Fact]
    public void Try_on_details_carry_a_garment_s_measurements_and_the_prompt_uses_them()
    {
        var details = TryOnGarment.DetailsOf("coat", "40R", "navy", null, null, null, null,
            [new() { Name = "sleeve", Value = "25 in" }, new() { Name = "back length", Value = "33 in" }]);
        Assert.Equal("coat; size 40R (chest 40 in, regular length); back length 33 in, sleeve 25 in; navy", details);

        var prompt = TryOnPrompt.Build("front", [new("front")], [new("Navy coat", false, details, Measured: true)], null, new TryOnBody("5 ft 7 in", null, null));
        Assert.Contains("use them with the person's height to place its hems and sleeve ends", prompt);
        Assert.DoesNotContain("own measurements", TryOnPrompt.Build("front", [new("front")], [new("Navy coat", false, "coat")]));
    }

    [Fact]
    public async Task Today_asks_for_missing_measurements_and_a_height()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        db.Accounts.Add(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" });
        db.Garments.AddRange(Piece("pants", "32x30"), Piece("shirt", "M"), Piece("sneakers", "US 10"), Piece("glasses", "52-18-145"));
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        var me = new CurrentAccount { Id = Adam };
        var weather = new WeatherService(null!, db, me, NullLogger<WeatherService>.Instance);
        var today = new TodayService(db, me, weather, new OutfitService(db, me, Links.None, weather));

        var actions = JsonSerializer.SerializeToElement(await today.TodayAsync(null, 0), Web).GetProperty("actions").EnumerateArray().ToList();
        var measurements = Assert.Single(actions, a => a.GetProperty("kind").GetString() == "measurements");
        Assert.Equal("2 garments are missing measurements", measurements.GetProperty("text").GetString());
        Assert.Equal("#/wardrobe?missing=measurements", measurements.GetProperty("link").GetString());
        Assert.Equal("#/sizes", Assert.Single(actions, a => a.GetProperty("kind").GetString() == "height").GetProperty("link").GetString());

        db.StyleProfiles.Add(new StyleProfile { OwnerId = Adam, Measurements = [new() { Name = "Height", Value = "5 ft 7 in" }] });
        await db.SaveChangesAsync(TestContext.Current.CancellationToken);
        actions = JsonSerializer.SerializeToElement(await today.TodayAsync(null, 0), Web).GetProperty("actions").EnumerateArray().ToList();
        Assert.DoesNotContain(actions, a => a.GetProperty("kind").GetString() == "height");
    }
}
