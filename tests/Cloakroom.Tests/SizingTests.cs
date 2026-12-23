using System.Text.Json;

namespace Cloakroom.Tests;

public class SizingTests : IDisposable
{
    private readonly TestDb store = new();
    private readonly Guid me = Guid.CreateVersion7();
    private readonly Guid someoneElse = Guid.CreateVersion7();

    public void Dispose() => store.Dispose();

    private async Task<JsonElement> AdviseAsync(string? brand, string category)
    {
        using var db = store.Open(me);
        var result = await new SizingService(db, Links.None).AdviseAsync(brand, category);
        return JsonSerializer.SerializeToElement(result);
    }

    private async Task AddAsync(Guid owner, params Garment[] pieces)
    {
        using var db = store.Open(owner);
        foreach (var p in pieces) p.OwnerId = owner;
        db.Garments.AddRange(pieces);
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Two_good_fits_from_the_same_brand_and_kind_give_high_confidence()
    {
        await AddAsync(me,
            Wardrobe.Piece("Chinos", "trousers", brand: "Acme", size: "32/32", fit: "good"),
            Wardrobe.Piece("Cords", "trousers", brand: "acme", size: "32/32", fit: "good"));

        var advice = await AdviseAsync("Acme", "trousers");

        Assert.Equal("32/32", advice.GetProperty("suggestion").GetString());
        Assert.Equal("high", advice.GetProperty("confidence").GetString());
    }

    [Fact]
    public async Task Other_brands_give_low_confidence_and_name_each_brand()
    {
        await AddAsync(me, Wardrobe.Piece("Oxford", "shirt", brand: "Other", size: "M", fit: "good"));

        var advice = await AdviseAsync("Acme", "shirt");

        Assert.Equal("low", advice.GetProperty("confidence").GetString());
        Assert.Contains("Other in M", advice.GetProperty("reasons")[0].GetString());
    }

    [Fact]
    public async Task A_size_that_was_too_small_suggests_going_up()
    {
        await AddAsync(me, Wardrobe.Piece("Tight tee", "t-shirt", brand: "Acme", size: "S", fit: "small"));

        var advice = await AdviseAsync("Acme", "t-shirt");

        Assert.Equal("A size up from S", advice.GetProperty("suggestion").GetString());
        Assert.Equal("low", advice.GetProperty("confidence").GetString());
    }

    [Fact]
    public async Task Another_persons_sizes_are_never_used()
    {
        await AddAsync(someoneElse, Wardrobe.Piece("Their chinos", "trousers", brand: "Acme", size: "28/30", fit: "good"));

        var advice = await AdviseAsync("Acme", "trousers");

        Assert.False(advice.TryGetProperty("suggestion", out var s) && s.ValueKind == JsonValueKind.String);
        Assert.Equal("none", advice.GetProperty("confidence").GetString());
    }
}
