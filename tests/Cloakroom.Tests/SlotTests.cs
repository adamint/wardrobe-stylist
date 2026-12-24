namespace Cloakroom.Tests;

public class SlotTests
{
    [Theory]
    [InlineData("pants", "bottom")]
    [InlineData("Hiking pants", "bottom")]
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
    [InlineData(" Sneaker ", "sneakers")]
    [InlineData("tee", "t-shirt")]
    [InlineData("Chinos", "chinos")]
    public void Categories_are_stored_lower_case_with_singular_forms_folded_in(string category, string normalized) =>
        Assert.Equal(normalized, Categories.Normalize(category));
}
