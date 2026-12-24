namespace Cloakroom.Tests;

public class LookRankerTests
{
    private static Look L(string key, string? caution = null) =>
        new(key, [new LookPiece(Guid.NewGuid(), "top", key, "")], 1, ["Rule note."], [], Caution: caution);

    private static readonly RankGroup[] Groups =
    [
        new("Casual", [L("a"), L("b"), L("c"), L("d", "Shorts in winter.")], 2),
        new("Work", [L("e"), L("f")], 1),
    ];

    [Fact]
    public void Picks_reorder_looks_and_carry_the_models_reason()
    {
        var ranked = LookRanker.Apply(Groups, """{"picks":[{"look":"L4","reason":"  the hoodie softens the shorts  "},{"look":"L2","reason":"Easy pairing."},{"look":"L6","reason":"Sharp."}]}""")!;

        Assert.Equal(["d", "b"], ranked[0].Select(l => l.Key));
        Assert.Equal(["Shorts in winter.", "The hoodie softens the shorts."], ranked[0][0].Notes);
        Assert.Equal(["f"], ranked[1].Select(l => l.Key));
    }

    [Fact]
    public void Unknown_duplicate_and_overflow_keys_are_ignored_and_gaps_fill_in_rule_order()
    {
        var ranked = LookRanker.Apply(Groups, """{"picks":[{"look":"L99","reason":"Made up."},{"look":"L3"},{"look":"L3","reason":"Again."}]}""")!;

        Assert.Equal(["c", "a"], ranked[0].Select(l => l.Key));
        Assert.Equal(["Rule note."], ranked[0][0].Notes);
        Assert.Equal(["e"], ranked[1].Select(l => l.Key));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("""{"looks":[]}""")]
    [InlineData("""{"picks":[{"look":"L42","reason":"Nope."}]}""")]
    public void Unusable_answers_fall_back_to_rule_order(string content)
    {
        Assert.Null(LookRanker.Apply(Groups, content));
        Assert.Equal(["a", "b"], LookRanker.RuleOrder(Groups)[0].Select(l => l.Key));
    }

    [Fact]
    public async Task Without_a_model_the_rule_order_stands()
    {
        using var store = new TestDb();
        var me = Guid.NewGuid();
        using var db = store.Open(me);
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        var called = false;
        var http = new FakeHttpFactory(new FakeHandler(_ => { called = true; return null; }));
        var ranker = new LookRanker(db, config, http, null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<LookRanker>.Instance);

        var ranked = await ranker.RankAsync(Groups, [], null);

        Assert.False(called);
        Assert.Equal(["a", "b"], ranked[0].Select(l => l.Key));
    }

    private sealed class FreeUsage : IAiUsageStore
    {
        public Task<int?> TryIncrementAsync(string month, string kind, int limit, CancellationToken ct) => Task.FromResult<int?>(1);
        public Task<bool> ClaimWarningAsync(string month, string kind, int threshold, CancellationToken ct) => Task.FromResult(false);
        public Task<Dictionary<string, int>> ReadAsync(string month, CancellationToken ct) => Task.FromResult(new Dictionary<string, int>());
    }

    // The stylist chat's "how to wear this" goes through the model's pick in one call, and a bad answer leaves the rule order.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Styling_a_pinned_piece_uses_one_model_pick_or_the_rule_order(bool answers)
    {
        using var store = new TestDb();
        var me = Guid.NewGuid();
        using var db = store.Open(me);
        var shorts = Wardrobe.Piece("Ponto Shorts", "shorts", "navy", owner: me);
        db.Accounts.Add(new Account { Id = me, Email = "adam@example.com", DisplayName = "Adam" });
        db.Garments.AddRange([shorts,
            Wardrobe.Piece("Crew tee", "t-shirt", "white", owner: me), Wardrobe.Piece("Gray tee", "t-shirt", "gray", owner: me),
            Wardrobe.Piece("Navy polo", "polo", "navy", owner: me), Wardrobe.Piece("Achilles low sneakers", "sneakers", "white", owner: me),
            Wardrobe.Piece("Leather slides", "sandals", "brown", owner: me)]);
        await db.SaveChangesAsync();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cloakroom:Ai:Endpoint"] = "https://model.test/v1", ["Cloakroom:Ai:Key"] = "k", ["Cloakroom:Ai:Model"] = "m",
        }).Build();
        var content = answers ? """{"picks":[{"look":"L2","reason":"The polo dresses up the shorts a little."}]}""" : """{"picks":[{"look":"L99"}]}""";
        var handler = new FakeHandler(_ => FakeHandler.Text(System.Text.Json.JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } }), "application/json"));
        var budget = new AiBudget(new FreeUsage(), db, config, TimeProvider.System, new Microsoft.Extensions.DependencyInjection.ServiceCollection().BuildServiceProvider(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<AiBudget>.Instance);
        var ranker = new LookRanker(db, config, new FakeHttpFactory(handler), budget, Microsoft.Extensions.Logging.Abstractions.NullLogger<LookRanker>.Instance);
        var account = new CurrentAccount { Id = me };
        var weather = new WeatherService(null!, db, account, Microsoft.Extensions.Logging.Abstractions.NullLogger<WeatherService>.Instance);
        var offline = new LookRanker(db, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), new FakeHttpFactory(handler), budget,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<LookRanker>.Instance);
        var rules = new OutfitService(db, account, Links.None, weather, offline);
        var ranked = new OutfitService(db, account, Links.None, weather, ranker);

        var plain = System.Text.Json.JsonSerializer.SerializeToElement((await rules.StyleTogetherAsync([shorts.Id], "casual")).Results, System.Text.Json.JsonSerializerOptions.Web)[0].GetProperty("looks");
        var result = System.Text.Json.JsonSerializer.SerializeToElement((await ranked.StyleTogetherAsync([shorts.Id], "casual")).Results, System.Text.Json.JsonSerializerOptions.Web)[0].GetProperty("looks");

        Assert.Single(handler.Seen);
        var keys = result.EnumerateArray().Select(l => l.GetProperty("key").GetString()).ToList();
        var ruleKeys = plain.EnumerateArray().Select(l => l.GetProperty("key").GetString()).ToList();
        if (answers)
        {
            Assert.Equal(ruleKeys[1], keys[0]);
            Assert.Contains("The polo dresses up the shorts a little.", result[0].GetProperty("notes").EnumerateArray().Select(n => n.GetString()));
        }
        else Assert.Equal(ruleKeys, keys);
    }
}
