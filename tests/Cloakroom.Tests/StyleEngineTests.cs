namespace Cloakroom.Tests;

public class StyleEngineTests
{
    private static readonly HashSet<string> NoneDismissed = [];

    private static List<Garment> Everyday() =>
    [
        Wardrobe.Piece("Navy oxford shirt", "shirt", "navy"),
        Wardrobe.Piece("Grey trousers", "trousers", "grey"),
        Wardrobe.Piece("Orange tee", "t-shirt", "orange"),
        Wardrobe.Piece("White sneakers", "sneakers", "white"),
        Wardrobe.Piece("Camel coat", "coat", "camel"),
    ];

    [Fact]
    public void Locked_piece_is_always_in_the_look()
    {
        var wardrobe = Everyday();
        var tee = wardrobe.Single(g => g.Name == "Orange tee");
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [tee.Id], 0, 3), null, [], NoneDismissed);

        Assert.NotEmpty(looks);
        Assert.All(looks, l => Assert.Contains(l.Pieces, p => p.GarmentId == tee.Id));
    }

    [Fact]
    public void Excluded_pieces_are_never_suggested()
    {
        var wardrobe = Everyday();
        var shirt = wardrobe.Single(g => g.Name == "Navy oxford shirt");
        var looks = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [], 0, 3, [shirt.Id]), null, [], NoneDismissed);

        Assert.All(looks, l => Assert.DoesNotContain(l.Pieces, p => p.GarmentId == shirt.Id));
    }

    [Fact]
    public void Avoided_colours_lose_to_alternatives()
    {
        var wardrobe = Everyday();
        var profile = new StyleProfile { AvoidedColors = ["orange"] };
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("casual", Wardrobe.Mild, [], 0, 1), profile, [], NoneDismissed).Single();

        Assert.DoesNotContain(look.Pieces, p => p.Name == "Orange tee");
    }

    [Fact]
    public void Every_piece_has_a_reason()
    {
        var looks = StyleEngine.Suggest(Everyday(), new StyleRequest("dinner-party", Wardrobe.Cold, [], 0, 2), null, [], NoneDismissed);

        Assert.All(looks.SelectMany(l => l.Pieces), p => Assert.False(string.IsNullOrWhiteSpace(p.Reason)));
    }

    [Fact]
    public void Hiking_without_kit_lists_what_is_missing_instead_of_everyday_shoes()
    {
        var look = StyleEngine.Suggest(Everyday(), new StyleRequest("hiking", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.MissingItems ?? [], m => m.Contains("Hiking boots", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(look.Pieces, p => p.Name == "White sneakers");
    }

    [Fact]
    public void Hiking_uses_kit_made_for_it()
    {
        var wardrobe = Everyday();
        wardrobe.Add(Wardrobe.Piece("Trail runners", "hiking boots", "brown"));
        var look = StyleEngine.Suggest(wardrobe, new StyleRequest("hiking", Wardrobe.Mild, [], 0, 1), null, [], NoneDismissed).Single();

        Assert.Contains(look.Pieces, p => p.Name == "Trail runners");
        Assert.DoesNotContain(look.MissingItems ?? [], m => m.Contains("Hiking boots", StringComparison.OrdinalIgnoreCase));
    }
}
