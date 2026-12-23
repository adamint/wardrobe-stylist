namespace Cloakroom.Tests;

public class SlotTests
{
    [Theory]
    [InlineData("trousers", "bottom")]
    [InlineData("Hiking trousers", "bottom")]
    [InlineData("trail shoes", "shoes")]
    [InlineData("hiking boots", "shoes")]
    [InlineData("linen shirt", "top")]
    [InlineData("dress shirt", "top")]
    [InlineData("shirt dress", "dress")]
    [InlineData("rain coat", "outerwear")]
    [InlineData("wool cardigan", "layer")]
    [InlineData("cargo pants", "bottom")]
    [InlineData("silk scarf", "accessory")]
    [InlineData("something odd", "accessory")]
    [InlineData("bike jersey", "top")]
    [InlineData("cycling jersey", "top")]
    [InlineData("long sleeve shirt", "top")]
    [InlineData("running tights", "bottom")]
    [InlineData("sweatpants", "bottom")]
    [InlineData("suit", "suit")]
    [InlineData("navy wool suit", "suit")]
    [InlineData("suit jacket", "outerwear")]
    [InlineData("swimsuit", "swim")]
    [InlineData("baseball cap", "accessory")]
    [InlineData("tie", "accessory")]
    [InlineData("gold necklace", "accessory")]
    [InlineData("sunglasses", "accessory")]
    public void Free_text_categories_take_the_slot_of_their_garment_word(string category, string slot) =>
        Assert.Equal(slot, Slots.ForCategory(category));

    [Theory]
    [InlineData("Pants", "trousers")]
    [InlineData("sneakers", "trainers")]
    [InlineData("running sneakers", "running trainers")]
    [InlineData("cashmere sweater", "cashmere jumper")]
    [InlineData("sweatpants", "joggers")]
    [InlineData("jewelry", "jewellery")]
    [InlineData("tee", "t-shirt")]
    [InlineData("vest", "gilet")]
    [InlineData("suit vest", "suit vest")]
    [InlineData("chinos", "chinos")]
    public void Categories_are_stored_in_british_english(string category, string british) =>
        Assert.Equal(british, Categories.British(category));

    [Fact]
    public void British_categories_still_find_pieces_saved_with_us_words()
    {
        Assert.Contains("pants", Categories.Synonyms("trousers"));
        Assert.Contains("sneakers", Categories.Synonyms("Trainers"));
        Assert.Contains("vest", Categories.Synonyms("gilet"));
        Assert.Equal(["trainer", "sneaker"], Categories.SearchSynonyms("trainer"));
        Assert.Equal("layer", Slots.ForCategory("jumper"));
        Assert.Equal("outerwear", Slots.ForCategory("gilet"));
    }
}
