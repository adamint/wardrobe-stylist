using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

public class SearchAndImportTests : IDisposable
{
    private readonly TestDb store = new();

    public void Dispose() => store.Dispose();

    [Fact]
    public void Stylist_search_keeps_color_and_pattern_words()
    {
        Assert.Equal("blue striped shirts", StylistService.SearchTerm("find my blue striped shirts"));
        Assert.Equal("linen pants", StylistService.SearchTerm("do i have any linen pants?"));
    }

    [Fact]
    public void Search_words_drop_plurals_and_repeats()
    {
        Assert.Equal(["blue", "stripe", "shirt"], GarmentService.SearchWords("Blue stripes, shirts SHIRT"));
        Assert.Equal(["dress"], GarmentService.SearchWords("dress"));
    }

    [Fact]
    public async Task Every_search_word_has_to_match()
    {
        var me = Guid.NewGuid();
        using (var db = store.Open(me))
        {
            db.Garments.AddRange(
                Wardrobe.Piece("oxford", "shirt", "blue", "striped", owner: me),
                Wardrobe.Piece("tee", "shirt", "blue", "solid", owner: me),
                Wardrobe.Piece("poplin", "shirt", "white", "striped", owner: me));
            await db.SaveChangesAsync();
        }
        using var read = store.Open(me);

        var found = GarmentService.Matching(read.Garments, "blue striped shirts").Select(g => g.Name).ToList();

        Assert.Equal(["oxford"], found);
    }

    [Fact]
    public async Task Retried_trip_create_returns_the_same_trip_but_only_for_its_owner()
    {
        Guid me = Guid.NewGuid(), other = Guid.NewGuid();
        var input = new TripInput("Lisbon", "Lisbon", new DateOnly(2026, 6, 1), null, null, null, null, null, null, null, RequestId: "retry-1");
        TripService Trips(CloakroomDb db, Guid owner) => new(db, new CurrentAccount { Id = owner }, null!, AnyPlace.Weather(db, owner), Links.None);

        Guid first, again, theirs;
        using (var db = store.Open(me)) first = (await Trips(db, me).CreateAsync(input)).Id;
        using (var db = store.Open(me)) again = (await Trips(db, me).CreateAsync(input)).Id;
        using (var db = store.Open(other)) theirs = (await Trips(db, other).CreateAsync(input)).Id;

        Assert.Equal(first, again);
        Assert.NotEqual(first, theirs);
    }

    [Fact]
    public void An_older_client_still_sending_trip_reminders_is_accepted()
    {
        var input = System.Text.Json.JsonSerializer.Deserialize<TripInput>("""{"name":"Lisbon","reminders":true,"laundry":false}""", System.Text.Json.JsonSerializerOptions.Web)!;

        Assert.Equal("Lisbon", input.Name);
        Assert.False(input.Laundry);
    }

    [Fact]
    public async Task Upload_request_ids_are_looked_up_within_the_signed_in_account()
    {
        Guid me = Guid.NewGuid(), other = Guid.NewGuid();
        using (var db = store.Open(other))
        {
            db.Jobs.Add(new Job { OwnerId = other, Kind = "intake", GarmentId = Guid.NewGuid(), RequestId = "same" });
            await db.SaveChangesAsync();
        }
        using var mine = store.Open(me);

        Assert.False(await mine.Jobs.AnyAsync(j => j.RequestId == "same"));
    }

    [Fact]
    public void Pending_match_options_follow_their_evidence_to_new_ids()
    {
        Guid kept = Guid.NewGuid(), renamed = Guid.NewGuid(), gone = Guid.NewGuid();
        var options = new[] { $"{kept}|Shop A", $"{gone}|Shop B", "none|Neither of these" };

        var remapped = GarmentService.RemapOptions(options, id => id == kept ? renamed : null);

        Assert.Equal([$"{renamed}|Shop A", "none|Neither of these"], remapped);
    }

    [Fact]
    public void Imported_profile_adds_to_the_current_one_without_changing_consent()
    {
        var mine = new StyleProfile { OwnerId = Guid.NewGuid(), LikedColors = ["navy"], Measurements = [new() { Name = "chest", Value = "40" }] };
        var from = new StyleProfile
        {
            OwnerId = Guid.NewGuid(), LikedColors = ["Navy", "olive"], AvoidedColors = ["orange"], PaletteNotes = "Soft fall", AiOptOut = true,
            Measurements = [new() { Name = "Chest", Value = "42" }, new() { Name = "inseam", Value = "32" }],
        };
        var owner = mine.OwnerId;

        GarmentService.MergeProfile(mine, from);

        Assert.Equal(owner, mine.OwnerId);
        Assert.Equal(["navy", "olive"], mine.LikedColors);
        Assert.Equal(["orange"], mine.AvoidedColors);
        Assert.Equal("Soft fall", mine.PaletteNotes);
        Assert.False(mine.AiOptOut);
        Assert.Equal([("chest", "40"), ("inseam", "32")], mine.Measurements.Select(m => (m.Name, m.Value)));
    }
}
