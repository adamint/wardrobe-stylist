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
    public void Free_text_categories_take_the_slot_of_their_garment_word(string category, string slot) =>
        Assert.Equal(slot, Slots.ForCategory(category));
}
