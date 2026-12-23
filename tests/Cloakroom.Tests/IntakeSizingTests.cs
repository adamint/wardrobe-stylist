using System.Text.Json;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class IntakeSizingTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (GarmentService Garments, SizingService Sizing, CloakroomDb Db) Service(TestDb store)
    {
        var db = store.Open(Adam);
        var garments = new GarmentService(db, new CurrentAccount { Id = Adam }, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")),
            new JobQueue(new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()),
            Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);
        return (garments, new SizingService(db, Links.None), db);
    }

    private static Garment Draft(string name, string category, string? size = null)
    {
        var g = Wardrobe.Piece(name, category, size: size, owner: Adam);
        g.Status = GarmentStatus.Draft;
        return g;
    }

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Theory]
    [InlineData("Navy Quince linen shirt, bought spring 2024, size M", "M")]
    [InlineData("size medium", "M")]
    [InlineData("Levi's 501, size 32x30", "32x30")]
    [InlineData("jeans W32 L30", "W32 L30")]
    [InlineData("boots, UK 10", "UK 10")]
    [InlineData("chinos 34/32", "34x32")]
    [InlineData("sz 10.5 trainers", "10.5")]
    [InlineData("A grey scarf from my mum", null)]
    public void Size_is_read_from_what_the_person_said(string text, string? expected) =>
        Assert.Equal(expected, IntakeHints.SizeFrom(text));

    [Fact]
    public void Details_become_notes_a_confirmed_size_and_a_listing_source()
    {
        var hint = IntakeHints.Parse("Navy linen shirt, size M https://www.onequince.com/products/linen-shirt.");
        Assert.Equal("https://www.onequince.com/products/linen-shirt", hint.Link);
        Assert.Equal("M", hint.Size);

        var g = Draft("New garment", "unknown");
        var link = IntakeHints.ApplyToDraft(g, hint);

        Assert.Equal(hint.Details, g.IntakeDetails);
        Assert.Equal(hint.Details, g.Notes);
        Assert.Equal("shirt", g.Category);
        Assert.DoesNotContain("category", g.ConfirmedFields);
        Assert.Equal("M", g.Size);
        Assert.Contains("size", g.ConfirmedFields);
        // The link is read first by the listing lookup, exactly like a link the person added.
        var source = Listings.PickSource(g, [link!]);
        Assert.Equal("https://www.onequince.com/products/linen-shirt", source.PageUrl);
        Assert.Same(link, source.From);
    }

    [Theory]
    [InlineData("Navy merino crew neck jumper from Uniqlo, bought autumn 2025. Size L, fits well.", "good")]
    [InlineData("fits me perfectly", "good")]
    [InlineData("Great fit", "good")]
    [InlineData("a bit tight across the shoulders", "small")]
    [InlineData("too snug now", "small")]
    [InlineData("slightly baggy", "large")]
    [InlineData("way too big", "large")]
    [InlineData("Uniqlo runs small, size L", null)]
    [InlineData("runs a bit large but fits well", "good")]
    [InlineData("not too tight", null)]
    [InlineData("size small", null)]
    [InlineData("fits well in the chest but too long", "good")]
    [InlineData("fits well but a bit loose at the waist", null)]
    public void Fit_is_read_from_what_the_person_said(string text, string? expected) =>
        Assert.Equal(expected, IntakeHints.FitFrom(text));

    [Fact]
    public void A_stated_fit_goes_on_the_draft_but_never_replaces_one_already_set()
    {
        var g = Draft("New garment", "jumper");
        IntakeHints.ApplyToDraft(g, IntakeHints.Parse("Size L, fits well."));
        Assert.Equal("L", g.Size);
        Assert.Equal("good", g.Fit);

        var marked = Draft("Jumper", "jumper");
        marked.Fit = "small";
        IntakeHints.ApplyToDraft(marked, IntakeHints.Parse("fits well"));
        Assert.Equal("small", marked.Fit);
    }

    [Fact]
    public void The_ai_fit_only_counts_when_the_person_said_something()
    {
        var g = Draft("New garment", "jumper");
        LabelAi.Apply(g, """{"fit":"Small"}""", "it's a little snug on me");
        Assert.Equal("small", g.Fit);

        var photoOnly = Draft("New garment", "jumper");
        LabelAi.Apply(photoOnly, """{"fit":"good"}""", null);
        Assert.Null(photoOnly.Fit);

        var marked = Draft("Jumper", "jumper");
        marked.Fit = "good";
        LabelAi.Apply(marked, """{"fit":"large"}""", "too big");
        Assert.Equal("good", marked.Fit);

        var nonsense = Draft("New garment", "jumper");
        LabelAi.Apply(nonsense, """{"fit":"snug"}""", "snug");
        Assert.Null(nonsense.Fit);
    }

    [Fact]
    public void An_explicit_size_and_link_win_over_the_text()
    {
        var hint = IntakeHints.Parse("size S, see https://example.com/a", "https://shop.example.com/b", "L");
        Assert.Equal("L", hint.Size);
        Assert.Equal("https://shop.example.com/b", hint.Link);
        Assert.Null(IntakeHints.Parse("hello", "javascript:alert(1)").Link);
    }

    [Fact]
    public void A_size_read_from_a_tag_is_only_a_suggestion_and_never_replaces_a_confirmed_one()
    {
        var g = Draft("New garment", "unknown");
        LabelAi.Apply(g, """{"name":"Navy linen shirt","category":"shirt","color":"Navy","brand":"Quince","size":"M","sizeSource":"tag"}""", "my Quince shirt");
        Assert.Null(g.Size);
        Assert.Equal("M", Assert.Single(g.Suggestions, s => s.Field == "size").Value);
        Assert.Equal("tag", g.Suggestions.Single(s => s.Field == "size").Source);
        Assert.Equal("Quince", g.Brand);
        Assert.Contains("brand", g.ConfirmedFields);
        Assert.DoesNotContain("color", g.ConfirmedFields);

        var confirmed = Draft("Shirt", "shirt", size: "L");
        confirmed.ConfirmedFields.Add("size");
        LabelAi.Apply(confirmed, """{"size":"M","sizeSource":"tag"}""", null);
        Assert.Equal("L", confirmed.Size);
        Assert.DoesNotContain(confirmed.Suggestions, s => s.Field == "size");
    }

    [Fact]
    public async Task A_size_on_an_order_note_is_suggested_and_a_chosen_order_sets_it()
    {
        using var store = new TestDb();
        var (garments, _, db) = Service(store);
        await using var _ = db;
        var g = Draft("Linen shirt", "shirt");
        db.Garments.Add(g);
        await db.SaveChangesAsync(Ct);

        var note = await garments.AddEvidenceAsync(g.Id, "note", null, "Order 1234: Linen shirt, Navy, Size: L", null, Ct);
        Assert.Equal("L", note.Size);
        Assert.Equal("purchase", Assert.Single(g.Suggestions, s => s.Field == "size").Source);
        Assert.Null(g.Size);

        await garments.SelectMatchAsync(g.Id, note.Id);
        Assert.Equal("L", g.Size);
    }

    [Fact]
    public async Task Order_evidence_never_overwrites_a_size_the_person_confirmed()
    {
        using var store = new TestDb();
        var (garments, _, db) = Service(store);
        await using var _ = db;
        var g = Draft("Linen shirt", "shirt", size: "M");
        g.ConfirmedFields.Add("size");
        db.Garments.Add(g);
        db.Evidence.Add(new Evidence { OwnerId = Adam, GarmentId = g.Id, Kind = "note", Size = "XL", Status = "candidate" });
        await db.SaveChangesAsync(Ct);
        var order = db.Evidence.Local.Single();

        await garments.SelectMatchAsync(g.Id, order.Id);

        Assert.Equal("M", g.Size);
        Assert.Equal("XL", Assert.Single(g.Suggestions, s => s.Field == "size").Value);
    }

    [Theory]
    [InlineData("shirt", true)]
    [InlineData("jeans", true)]
    [InlineData("trainers", true)]
    [InlineData("belt", true)]
    [InlineData("watch", true)]
    [InlineData("tote bag", false)]
    [InlineData("necklace", false)]
    [InlineData("scarf", false)]
    [InlineData("unknown", false)]
    public void Only_pieces_bought_by_size_are_asked(string category, bool sized) =>
        Assert.Equal(sized, SizeQuestions.IsSized(category));

    [Fact]
    public void The_question_waits_for_intake_and_skips_pieces_with_a_size()
    {
        var shirt = Draft("Shirt", "shirt");
        Assert.True(SizeQuestions.ShouldAsk(shirt, intakeRunning: false));
        Assert.False(SizeQuestions.ShouldAsk(shirt, intakeRunning: true));
        shirt.ListingStatus = "searching";
        Assert.False(SizeQuestions.ShouldAsk(shirt, intakeRunning: false));
        Assert.False(SizeQuestions.ShouldAsk(Draft("Shirt", "shirt", size: "M"), false));
        var active = Draft("Shirt", "shirt");
        active.Status = GarmentStatus.Active;
        Assert.False(SizeQuestions.ShouldAsk(active, false));
    }

    [Fact]
    public async Task Answering_the_size_question_confirms_size_and_fit_for_size_advice()
    {
        using var store = new TestDb();
        var (garments, sizing, db) = Service(store);
        await using var _ = db;
        var g = Draft("Oxford shirt", "shirt");
        g.Brand = "Quince";
        db.Garments.Add(g);
        await db.SaveChangesAsync(Ct);

        var question = Json(await garments.DetailAsync(g.Id)).GetProperty("sizeQuestion");
        Assert.Equal(SizeQuestions.Question, question.GetProperty("question").GetString());
        Assert.Contains("M|M", question.GetProperty("options").EnumerateArray().Select(o => o.GetString()));

        await garments.AnswerSizeAsync(g.Id, " M ", "good", unsure: false);
        Assert.Equal("M", g.Size);
        Assert.Equal("good", g.Fit);
        Assert.Contains("size", g.ConfirmedFields);
        Assert.Equal(JsonValueKind.Null, Json(await garments.DetailAsync(g.Id)).GetProperty("sizeQuestion").ValueKind);

        g.Status = GarmentStatus.Active;
        await db.SaveChangesAsync(Ct);
        var advice = Json(await sizing.AdviseAsync("Quince", "shirt"));
        Assert.Equal("M", advice.GetProperty("suggestion").GetString());
    }

    [Fact]
    public async Task Not_sure_stops_asking_and_a_bad_answer_is_refused()
    {
        using var store = new TestDb();
        var (garments, _, db) = Service(store);
        await using var _ = db;
        var g = Draft("Chinos", "chinos");
        db.Garments.Add(g);
        await db.SaveChangesAsync(Ct);

        await Assert.ThrowsAsync<ServiceException>(() => garments.AnswerSizeAsync(g.Id, "M", "baggy", false));
        await Assert.ThrowsAsync<ServiceException>(() => garments.AnswerSizeAsync(g.Id, " ", null, false));
        await garments.AnswerSizeAsync(g.Id, null, null, unsure: true);

        Assert.Null(g.Size);
        Assert.Equal(SizeQuestions.Dismissed, g.SizeQuestion);
        Assert.Equal(JsonValueKind.Null, Json(await garments.DetailAsync(g.Id)).GetProperty("sizeQuestion").ValueKind);
    }
}
