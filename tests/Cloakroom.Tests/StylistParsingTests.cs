namespace Cloakroom.Tests;

public class StylistParsingTests
{
    [Theory]
    [InlineData("what size long-sleeve shirts from uniqlo?", "long sleeve shirt")]
    [InlineData("what size bike jersey should i get", "bike jersey")]
    [InlineData("my size in jerseys", "jersey")]
    [InlineData("which size for polos", "polo")]
    [InlineData("what size sweatpants", "sweatpants")]
    [InlineData("what size suit", "suit")]
    public void Size_questions_find_the_category(string text, string expected) =>
        Assert.Equal(expected, StylistService.CategoryIn(text));

    [Theory]
    [InlineData("find all blue shirts", "blue shirts")]
    [InlineData("show me my polos", "polos")]
    [InlineData("do you see any of my linen trousers?", "linen trousers")]
    [InlineData("search for every striped tie please", "striped tie")]
    [InlineData("find some long sleeve shirts", "long sleeve shirts")]
    [InlineData("show me all my overalls and allover prints", "overalls and allover prints")]
    public void Search_terms_drop_request_words_but_keep_garment_words(string text, string expected) =>
        Assert.Equal(expected, StylistService.SearchTerm(text));

    [Fact]
    public void Find_all_blue_shirts_matches_a_plain_blue_shirt()
    {
        var shirts = new[] { Wardrobe.Piece("blue shirt", "shirt", color: "blue"), Wardrobe.Piece("red shirt", "shirt", color: "red") }.AsQueryable();
        var found = GarmentService.Matching(shirts, StylistService.SearchTerm("find all blue shirts")).ToList();
        Assert.Equal("blue shirt", Assert.Single(found).Name);
    }
}
