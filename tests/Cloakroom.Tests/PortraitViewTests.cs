using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class PortraitViewTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly MediaStore Media = new(new BlobServiceClient("UseDevelopmentStorage=true"));

    private static MediaAsset Portrait(string? view, int minutesAgo = 0) => new()
    {
        OwnerId = Adam, Kind = "portrait", BlobName = $"{Guid.NewGuid()}.jpg", ContentType = "image/jpeg", Size = 10, View = view,
        CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo),
    };

    [Theory]
    [InlineData("Front", "front")]
    [InlineData("45°", "three-quarter")]
    [InlineData("45 degrees", "three-quarter")]
    [InlineData("three_quarter", "three-quarter")]
    [InlineData("profile", "side")]
    [InlineData("rear", "back")]
    [InlineData("close-up", "face")]
    [InlineData("headshot", "face")]
    [InlineData("walking", null)]
    [InlineData("sideways", null)]
    [InlineData("", null)]
    public void Views_normalize_from_what_people_type(string raw, string? expected) => Assert.Equal(expected, PortraitViews.Normalize(raw));

    [Fact]
    public void An_untagged_or_unknown_portrait_reads_as_front()
    {
        Assert.Equal("front", PortraitViews.Of(null));
        Assert.Equal("front", PortraitViews.Of("upside down"));
        Assert.Equal("back", PortraitViews.Of("back"));
    }

    [Fact]
    public void A_try_on_angle_can_be_walking_but_never_a_face()
    {
        Assert.Equal("walking", PortraitViews.NormalizeAngle("Walking"));
        Assert.Equal("three-quarter", PortraitViews.NormalizeAngle("45"));
        Assert.Null(PortraitViews.NormalizeAngle("face"));
        Assert.Null(PortraitViews.NormalizeAngle("upside down"));
    }

    [Fact]
    public void The_base_photo_is_the_angle_asked_for_then_front_45_side_back_and_never_the_face()
    {
        var face = Portrait("face");
        var side = Portrait("side", 5);
        var oldBack = Portrait("back", 20);
        var newBack = Portrait("back", 1);
        var quarter = Portrait("three-quarter", 10);
        Assert.Same(newBack, PortraitViews.PickBase([face, side, oldBack, newBack, quarter], "back"));
        Assert.Same(quarter, PortraitViews.PickBase([face, side, newBack, quarter], "front"));
        Assert.Same(quarter, PortraitViews.PickBase([face, side, newBack, quarter], "walking"));
        Assert.Same(side, PortraitViews.PickBase([face, side, newBack], "front"));
        var untagged = Portrait(null, 30);
        Assert.Same(untagged, PortraitViews.PickBase([face, side, untagged], null));
        Assert.Null(PortraitViews.PickBase([face], "front"));
    }

    [Fact]
    public void References_send_the_face_first_then_the_closest_angle_then_the_other_views_up_to_four()
    {
        var face = Portrait("face");
        var front = Portrait("front");
        var quarter = Portrait("three-quarter");
        var side = Portrait("side");
        var back = Portrait("back");
        var oldFront = Portrait("front", 60);
        var refs = PortraitViews.References([front, oldFront, back, side, quarter, face], "side");
        Assert.Equal([face, side, front, quarter], refs);
        Assert.Equal([front], PortraitViews.References([front, oldFront], "back"));
        Assert.Equal([face], PortraitViews.References([face], "front"));
    }

    [Fact]
    public void The_prompt_numbers_people_then_garments_and_asks_for_garment_backs_from_behind()
    {
        var prompt = TryOnPrompt.Build("back", [new("face"), new("front")], [new("Navy coat", true), new("Chinos", false, "trousers; stone; wide fit")], "the hair was too short", "Height 5'10\"");
        Assert.Contains("person in images 1 to 2, wearing the garments in images 3 to 4", prompt);
        Assert.Contains("Image 1: the person, a close-up of their face", prompt);
        Assert.Contains("Image 2: the person, full length, from the front", prompt);
        Assert.Contains("Image 3: a garment to wear, Navy coat, photographed from the back", prompt);
        Assert.Contains("Image 4: a garment to wear, Chinos (trousers; stone; wide fit).", prompt);
        Assert.Contains("The person's measurements: Height 5'10\".", prompt);
        Assert.Contains("Don't make them taller", prompt);
        Assert.Contains("Show the back of every garment", prompt);
        Assert.Contains("A previous attempt was off: the hair was too short.", prompt);
        Assert.True(prompt.IndexOf("Likeness above everything", StringComparison.Ordinal) < prompt.IndexOf("Every garment exactly", StringComparison.Ordinal));

        var front = TryOnPrompt.Build("front", [new("front")], [new("Tee", false)]);
        Assert.Contains("person in image 1, wearing the garments in image 2", front);
        Assert.DoesNotContain("back of every garment", front);
        Assert.DoesNotContain("previous attempt", front);
    }

    [Fact]
    public void A_check_passes_only_when_every_part_matches_and_garbage_never_passes()
    {
        var pass = TryOnCheck.Parse("""{"samePerson":true,"build":true,"skinAndHair":true,"garments":true,"score":8,"problems":""}""");
        var close = TryOnCheck.Parse("""{"samePerson":true,"build":false,"skinAndHair":true,"garments":true,"score":9,"problems":"too slim"}""");
        var low = TryOnCheck.Parse("""{"samePerson":true,"build":true,"skinAndHair":true,"garments":true,"score":6.4}""");
        Assert.True(pass!.Passed);
        Assert.False(close!.Passed);
        Assert.Equal("too slim", close.Problems);
        Assert.False(low!.Passed);
        Assert.Equal(10, TryOnCheck.Parse("""{"score":15}""")!.Score);
        Assert.Null(TryOnCheck.Parse("not json"));
        Assert.Null(TryOnCheck.Parse("[1]"));

        Assert.True(TryOnCheck.Better(pass, close));
        Assert.False(TryOnCheck.Better(close, pass));
        Assert.True(TryOnCheck.Better(close, low));
        Assert.True(TryOnCheck.Better(low, null));
        Assert.False(TryOnCheck.Better(null, low));
    }

    [Theory]
    [InlineData("gpt-image-1", "high")]
    [InlineData("gpt-image-1.5", "high")]
    [InlineData("GPT-Image-1-2025-04-15", "high")]
    [InlineData("gpt-image-1-mini", null)]
    [InlineData("gpt-image-2", null)]
    [InlineData(null, null)]
    public void High_input_fidelity_is_sent_only_to_models_that_take_it(string? model, string? expected) => Assert.Equal(expected, TryOnPrompt.Fidelity(model));

    private static VisualizerService Visualizer(CloakroomDb db) => new(db, new CurrentAccount { Id = Adam },
        new GarmentService(db, new CurrentAccount { Id = Adam }, Media, new JobQueue(new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)),
            Options.Create(new CloakroomOptions()), Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance),
        Media, Links.None, new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(), Options.Create(new CloakroomOptions()),
        new JobQueue(new FakeQueues()), NullLogger<VisualizerService>.Instance);

    [Fact]
    public async Task A_look_board_uses_the_chosen_angle_and_a_face_alone_is_not_enough()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var face = Portrait("face");
        var tee = Wardrobe.Piece("White tee", "t-shirt", "white", owner: Adam);
        db.Media.Add(face);
        db.Garments.Add(tee);
        await db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<ServiceException>(() => Visualizer(db).CreateAsync(new VisualizeInput(null, [tee.Id], "board", "a", "front")));
        Assert.Contains("full-length", error.Message);
        error = await Assert.ThrowsAsync<ServiceException>(() => Visualizer(db).CreateAsync(new VisualizeInput(face.Id, [tee.Id], "board", "b")));
        Assert.Contains("full-length", error.Message);

        var front = Portrait("front");
        var side = Portrait("side");
        db.Media.AddRange(front, side);
        await db.SaveChangesAsync();
        error = await Assert.ThrowsAsync<ServiceException>(() => Visualizer(db).CreateAsync(new VisualizeInput(null, [tee.Id], "board", "c", "upside down")));
        Assert.Equal(400, error.Status);

        var board = await Visualizer(db).CreateAsync(new VisualizeInput(null, [tee.Id], "board", "d", "side"));
        Assert.Equal(side.Id, board.PortraitAssetId);
        Assert.Equal("side", board.View);
        // No back photo, so a board falls back to the front one and says it's a front view.
        board = await Visualizer(db).CreateAsync(new VisualizeInput(null, [tee.Id], "board", "e", "back"));
        Assert.Equal(front.Id, board.PortraitAssetId);
        Assert.Equal("front", board.View);
    }

    [Fact]
    public async Task A_portrait_view_can_be_changed_to_a_known_view_only()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var p = Portrait(null);
        db.Media.Add(p);
        await db.SaveChangesAsync();

        await Visualizer(db).SetPortraitViewAsync(p.Id, "45°");
        db.ChangeTracker.Clear();
        Assert.Equal("three-quarter", (await db.Media.SingleAsync(m => m.Id == p.Id)).View);

        Assert.Equal(400, (await Assert.ThrowsAsync<ServiceException>(() => Visualizer(db).SetPortraitViewAsync(p.Id, "walking"))).Status);
        Assert.Equal(404, (await Assert.ThrowsAsync<ServiceException>(() => Visualizer(db).SetPortraitViewAsync(Guid.NewGuid(), "front"))).Status);
    }
}
