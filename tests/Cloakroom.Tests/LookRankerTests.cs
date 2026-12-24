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
}
