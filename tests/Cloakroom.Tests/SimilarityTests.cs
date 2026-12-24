namespace Cloakroom.Tests;

public class SimilarityTests
{
    [Fact]
    public void Same_category_colour_and_pattern_ranks_above_a_different_piece()
    {
        var shirt = Wardrobe.Piece("Blue striped shirt", "shirt", "light blue", "striped");
        var twin = Wardrobe.Piece("Pale blue stripe", "shirt", "blue", "striped");
        var other = Wardrobe.Piece("Red check shirt", "shirt", "red", "check");

        var close = GarmentService.Similarity(shirt, twin, out var whyClose);
        var far = GarmentService.Similarity(shirt, other, out var whyFar);

        Assert.True(close > far);
        Assert.Contains("same colour family", whyClose);
        Assert.Contains("also striped", whyClose);
        Assert.Contains("red instead of light blue", whyFar);
    }

    [Fact]
    public void Brand_match_is_case_insensitive()
    {
        var a = Wardrobe.Piece("A", "shirt", brand: "Uniqlo");
        var b = Wardrobe.Piece("B", "shirt", brand: "UNIQLO");

        GarmentService.Similarity(a, b, out var why);

        Assert.Contains("also UNIQLO", why);
    }
}
