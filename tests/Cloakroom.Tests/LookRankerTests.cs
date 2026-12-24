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
        var ranked = LookRanker.Apply(Groups, """{"picks":[{"look":"L4","reason":"  the dark colors keep it quiet for a winter evening  "},{"look":"L2","reason":"Easy pairing."},{"look":"L6","reason":"Sharp."}]}""")!;

        Assert.Equal(["d", "b"], ranked[0].Select(l => l.Key));
        Assert.Equal(["Shorts in winter.", "The dark colors keep it quiet for a winter evening."], ranked[0][0].Notes);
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
    public void A_reason_naming_a_piece_the_look_lacks_or_saying_nothing_is_dropped_for_the_rule_note()
    {
        static Look Worn(string key, params (string Name, string Category)[] pieces) =>
            new(key, pieces.Select(p => new LookPiece(Guid.NewGuid(), "top", p.Name, "", p.Category)).ToList(), 1, ["Rule note."], []);
        RankGroup[] groups =
        [
            new("Work", [
                Worn("a", ("Bengal stripe poplin shirt", "shirt"), ("Merino crew jumper", "sweater"), ("Grey wool trousers", "pants"), ("Wool topcoat", "coat")),
                Worn("b", ("Light blue oxford shirt", "shirt"), ("484 slim chinos", "chinos"), ("Iron Ranger boots", "boots")),
                Worn("c", ("White oxford shirt", "shirt"), ("511 slim jeans", "jeans"), ("Iron Ranger boots", "boots"))], 3),
        ];

        var ranked = LookRanker.Apply(groups, """{"picks":[{"look":"L1","reason":"The merino under the blazer keeps the stripes quiet."},{"look":"L2","reason":"The boots blend warmth and texture."},{"look":"L3","reason":"Rinse denim and brown boots shrug off the drizzle."}]}""")!;

        Assert.Equal(["Rule note."], ranked[0][0].Notes);
        Assert.Equal(["Rule note."], ranked[0][1].Notes);
        Assert.Equal(["Rinse denim and brown boots shrug off the drizzle."], ranked[0][2].Notes);
    }

    [Fact]
    public void Kit_groups_keep_the_rule_order()
    {
        RankGroup[] groups = [new("Ski", [L("jacket"), L("parka"), L("shell")], 2, Kit: true), new("Casual", [L("a"), L("b")], 1)];

        var ranked = LookRanker.Apply(groups, """{"picks":[{"look":"L2","reason":"Navy matches."},{"look":"L5","reason":"Easy pairing."}]}""")!;

        Assert.Equal(["jacket", "parka"], ranked[0].Select(l => l.Key));
        Assert.Equal(["b"], ranked[1].Select(l => l.Key));
    }

    [Fact]
    public void A_reason_about_a_collar_needs_a_collared_shirt_in_the_look()
    {
        static Look Worn(string key, params (string Name, string Category)[] pieces) =>
            new(key, pieces.Select(p => new LookPiece(Guid.NewGuid(), "top", p.Name, "", p.Category)).ToList(), 1, ["Rule note."], []);
        RankGroup[] groups =
        [
            new("Date", [
                Worn("a", ("Organic cotton crew tee", "t-shirt"), ("Merino crew jumper", "sweater"), ("511 slim jeans", "jeans")),
                Worn("b", ("White oxford shirt", "shirt"), ("Merino crew jumper", "sweater"), ("511 slim jeans", "jeans"))], 2),
        ];

        var ranked = LookRanker.Apply(groups, """{"picks":[{"look":"L1","reason":"The merino keeps the collar on show."},{"look":"L2","reason":"The merino keeps the collar on show."}]}""")!;

        Assert.Equal(["Rule note."], ranked[0][0].Notes);
        Assert.Equal(["The merino keeps the collar on show."], ranked[0][1].Notes);
    }

    [Fact]
    public void A_pick_that_only_swaps_the_shirt_gives_way_to_a_different_outfit()
    {
        Guid jeans = Guid.NewGuid(), boots = Guid.NewGuid();
        static LookPiece P(Guid id, string slot, string name) => new(id, slot, name, "");
        Look Outfit(string key, Guid bottom, Guid shoes, string top) =>
            new(key, [P(Guid.NewGuid(), "top", top), P(bottom, "bottom", "pants"), P(shoes, "shoes", "shoes")], 1, ["Rule note."], []);
        RankGroup[] groups =
        [
            new("Casual", [
                Outfit("white", jeans, boots, "White oxford"),
                Outfit("blue", jeans, boots, "Blue oxford"),
                Outfit("chinos", Guid.NewGuid(), Guid.NewGuid(), "Gray tee")], 2),
        ];

        var ranked = LookRanker.Apply(groups, """{"picks":[{"look":"L1"},{"look":"L2"}]}""")!;

        Assert.Equal(["white", "chinos"], ranked[0].Select(l => l.Key));
    }

    [Fact]
    public void A_reserved_look_in_the_rules_picks_survives_the_models_choice()
    {
        RankGroup[] groups = [new("Dinner party", [L("a"), L("b"), L("suit") with { Reserved = true }, L("c")], 3)];

        var ranked = LookRanker.Apply(groups, """{"picks":[{"look":"L1"},{"look":"L2"},{"look":"L4"}]}""")!;

        Assert.Equal(["a", "b", "suit"], ranked[0].Select(l => l.Key));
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
        var content = answers ? """{"picks":[{"look":"L2","reason":"Navy and white keep the shorts easy for a weekend."}]}""" : """{"picks":[{"look":"L99"}]}""";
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
            Assert.Contains("Navy and white keep the shorts easy for a weekend.", result[0].GetProperty("notes").EnumerateArray().Select(n => n.GetString()));
        }
        else Assert.Equal(ruleKeys, keys);
    }
}
