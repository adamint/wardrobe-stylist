using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;

namespace Cloakroom.Tests;

public class GarmentLooksTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Mum = Guid.NewGuid();

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    private static List<Garment> Wardrobe3(Guid owner) =>
    [
        Wardrobe.Piece("Navy oxford shirt", "shirt", "navy", owner: owner),
        Wardrobe.Piece("White tee", "t-shirt", "white", owner: owner),
        Wardrobe.Piece("Gray tee", "t-shirt", "gray", owner: owner),
        Wardrobe.Piece("Gray pants", "pants", "gray", owner: owner),
        Wardrobe.Piece("Dark jeans", "jeans", "navy", owner: owner),
        Wardrobe.Piece("Beige chinos", "chinos", "beige", owner: owner),
        Wardrobe.Piece("White sneakers", "sneakers", "white", owner: owner),
        Wardrobe.Piece("Brown loafers", "loafers", "brown", owner: owner),
        Wardrobe.Piece("Black boots", "boots", "black", owner: owner),
    ];

    private static GarmentLooksService Service(CloakroomDb db, Guid owner)
    {
        var me = new CurrentAccount { Id = owner };
        var weather = new WeatherService(null!, db, me, NullLogger<WeatherService>.Instance);
        return new GarmentLooksService(db, new OutfitService(db, me, Links.None, weather), weather, Links.None);
    }

    private static IEnumerable<Guid> Ids(JsonElement look) => look.GetProperty("look").GetProperty("pieces").EnumerateArray().Select(p => p.GetProperty("garmentId").GetGuid());

    [Fact]
    public void Looks_around_a_piece_always_include_it_and_never_repeat_a_companion()
    {
        var wardrobe = Wardrobe3(Adam);
        var shirt = wardrobe[0];
        var looks = GarmentLooks.Around(wardrobe, shirt, new StyleRequest("casual", Wardrobe.Mild, [shirt.Id], 0, 3), null, [], new HashSet<string>());

        Assert.Equal(3, looks.Count);
        Assert.All(looks, l => Assert.Contains(l.Pieces, p => p.GarmentId == shirt.Id));
        var companions = looks.SelectMany(l => l.Pieces.Select(p => p.GarmentId).Where(id => id != shirt.Id)).ToList();
        Assert.Equal(companions.Count, companions.Distinct().Count());
    }

    [Fact]
    public void A_small_wardrobe_repeats_only_the_slot_it_has_to()
    {
        var wardrobe = Wardrobe3(Adam).Where(g => g.Name != "Brown loafers" && g.Name != "Black boots").ToList();
        var shirt = wardrobe[0];
        var looks = GarmentLooks.Around(wardrobe, shirt, new StyleRequest("casual", Wardrobe.Mild, [shirt.Id], 0, 3), null, [], new HashSet<string>());

        Assert.Equal(3, looks.Count);
        Assert.All(looks, l => Assert.Empty(l.MissingSlots));
        Assert.Equal(3, looks.Select(l => l.Pieces.Single(p => p.Slot == "bottom").GarmentId).Distinct().Count());
    }

    [Fact]
    public void More_ideas_avoid_the_companions_already_shown()
    {
        var wardrobe = Wardrobe3(Adam);
        var pants = wardrobe[3];
        var first = GarmentLooks.Around(wardrobe, pants, new StyleRequest("casual", Wardrobe.Mild, [pants.Id], 0, 1), null, [], new HashSet<string>());
        var shown = first.SelectMany(l => l.Pieces.Select(p => p.GarmentId)).ToList();
        var next = GarmentLooks.Around(wardrobe, pants, new StyleRequest("casual", Wardrobe.Mild, [pants.Id], 1, 1, shown), null, [], new HashSet<string>());

        var look = Assert.Single(next);
        Assert.Contains(look.Pieces, p => p.GarmentId == pants.Id);
        Assert.Empty(look.Pieces.Select(p => p.GarmentId).Where(id => id != pants.Id).Intersect(shown));
    }

    [Fact]
    public async Task Looks_leave_out_deleted_and_archived_pieces_and_list_the_saved_outfits_with_it()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        db.Accounts.Add(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" });
        var wardrobe = Wardrobe3(Adam);
        db.Garments.AddRange(wardrobe);
        var (shirt, jeans, chinos) = (wardrobe[0], wardrobe[4], wardrobe[5]);
        jeans.Status = GarmentStatus.Archived;
        chinos.DeletedAt = DateTimeOffset.UtcNow;
        db.Outfits.AddRange(
            new Outfit { OwnerId = Adam, Name = "Office", Items = [new OutfitSlot { GarmentId = shirt.Id, Slot = "top" }, new OutfitSlot { GarmentId = chinos.Id, Slot = "bottom", Order = 1 }] },
            new Outfit { OwnerId = Adam, Name = "Weekend", Items = [new OutfitSlot { GarmentId = wardrobe[1].Id, Slot = "top" }] });
        await db.SaveChangesAsync();

        var result = Json(await Service(db, Adam).LooksAsync(shirt.Id, "casual", null, 0));

        var looks = result.GetProperty("looks").EnumerateArray().ToList();
        Assert.NotEmpty(looks);
        Assert.All(looks, l => Assert.Contains(shirt.Id, Ids(l)));
        Assert.All(looks, l => Assert.DoesNotContain(jeans.Id, Ids(l)));
        Assert.All(looks, l => Assert.DoesNotContain(chinos.Id, Ids(l)));
        // A look says something specific about itself or nothing: no stock line about a neutral palette.
        Assert.All(looks, l => Assert.NotEqual("A calm, neutral palette.", l.GetProperty("reason").GetString()));
        var saved = result.GetProperty("saved");
        Assert.Equal(1, saved.GetProperty("count").GetInt32());
        var office = saved.GetProperty("outfits")[0];
        Assert.Equal("Office", office.GetProperty("name").GetString());
        Assert.Equal([shirt.Id], office.GetProperty("pieces").EnumerateArray().Select(p => p.GetProperty("garmentId").GetGuid()));
    }

    [Fact]
    public async Task Only_the_owner_can_style_a_piece_and_only_while_it_is_in_the_wardrobe()
    {
        using var store = new TestDb();
        var wardrobe = Wardrobe3(Adam);
        using (var db = store.Open(Adam))
        {
            db.Accounts.AddRange(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" }, new Account { Id = Mum, Email = "mum@example.com", DisplayName = "Mum" });
            db.Garments.AddRange(wardrobe);
            wardrobe[1].Status = GarmentStatus.Archived;
            wardrobe[2].Status = GarmentStatus.Draft;
            await db.SaveChangesAsync();

            var archived = await Assert.ThrowsAsync<ServiceException>(() => Service(db, Adam).LooksAsync(wardrobe[1].Id, null, null, 0));
            Assert.Equal(409, archived.Status);
            var draft = await Assert.ThrowsAsync<ServiceException>(() => Service(db, Adam).LooksAsync(wardrobe[2].Id, null, null, 0));
            Assert.Equal(409, draft.Status);
        }
        using (var db = store.Open(Mum))
        {
            var foreign = await Assert.ThrowsAsync<ServiceException>(() => Service(db, Mum).LooksAsync(wardrobe[0].Id, null, null, 0));
            Assert.Equal(404, foreign.Status);
        }
    }
}
