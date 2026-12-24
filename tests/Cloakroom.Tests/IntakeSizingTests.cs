using System.Text.Json;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class IntakeSizingTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (GarmentService Garments, SizingService Sizing, CloakroomDb Db) Service(TestDb store, IConfiguration? config = null)
    {
        var db = store.Open(Adam);
        var garments = new GarmentService(db, new CurrentAccount { Id = Adam }, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")),
            new JobQueue(new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()),
            Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance, config);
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
    [InlineData("sz 10.5 sneakers", "10.5")]
    [InlineData("A gray scarf from my mum", null)]
    [InlineData("hoodie, size XXL", "XXL")]
    [InlineData("size 2xl", "2XL")]
    [InlineData("size XL/XXL", "XL/XXL")]
    [InlineData("size s/m", "S/M")]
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
    [InlineData("Navy merino crew neck sweater from Uniqlo, bought fall 2025. Size L, fits well.", "good")]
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
        var g = Draft("New garment", "sweater");
        IntakeHints.ApplyToDraft(g, IntakeHints.Parse("Size L, fits well."));
        Assert.Equal("L", g.Size);
        Assert.Equal("good", g.Fit);

        var marked = Draft("Sweater", "sweater");
        marked.Fit = "small";
        IntakeHints.ApplyToDraft(marked, IntakeHints.Parse("fits well"));
        Assert.Equal("small", marked.Fit);
    }

    [Fact]
    public void The_ai_fit_only_counts_when_the_person_said_something()
    {
        var g = Draft("New garment", "sweater");
        LabelAi.Apply(g, """{"fit":"Small"}""", "it's a little snug on me");
        Assert.Equal("small", g.Fit);

        var photoOnly = Draft("New garment", "sweater");
        LabelAi.Apply(photoOnly, """{"fit":"good"}""", null);
        Assert.Null(photoOnly.Fit);

        var marked = Draft("Sweater", "sweater");
        marked.Fit = "good";
        LabelAi.Apply(marked, """{"fit":"large"}""", "too big");
        Assert.Equal("good", marked.Fit);

        var nonsense = Draft("New garment", "sweater");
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
    public void A_color_given_with_a_photo_is_the_pieces_confirmed_color()
    {
        var g = Draft("New garment", "unknown");
        IntakeHints.ApplyToDraft(g, IntakeHints.Parse("my Ponto shorts", "https://vuori.com/products/ponto-short", color: " Light Taupe Heather "));
        Assert.Equal("light taupe heather", g.Color);
        Assert.Contains("color", g.ConfirmedFields);
    }

    [Fact]
    public void A_size_read_from_a_tag_fills_in_and_never_replaces_a_confirmed_one()
    {
        var g = Draft("New garment", "unknown");
        LabelAi.Apply(g, """{"name":"Navy linen shirt","category":"shirt","color":"Navy","brand":"Quince","size":"M","sizeSource":"tag"}""", "my Quince shirt");
        Assert.Equal("M", g.Size);
        Assert.Equal("tag", Assert.Single(g.AutoFilled, a => a.Field == "size").Source);
        Assert.DoesNotContain("size", g.ConfirmedFields);
        Assert.Equal("Quince", g.Brand);
        Assert.Contains("brand", g.ConfirmedFields);
        Assert.DoesNotContain("color", g.ConfirmedFields);

        var confirmed = Draft("Shirt", "shirt", size: "L");
        confirmed.ConfirmedFields.Add("size");
        LabelAi.Apply(confirmed, """{"size":"M","sizeSource":"tag"}""", null);
        Assert.Equal("L", confirmed.Size);
        Assert.Empty(confirmed.AutoFilled);
        Assert.DoesNotContain(confirmed.Suggestions, s => s.Field == "size");
    }

    [Fact]
    public async Task A_size_on_an_order_note_fills_in_and_a_chosen_order_keeps_it()
    {
        using var store = new TestDb();
        var (garments, _, db) = Service(store);
        await using var _ = db;
        var g = Draft("Linen shirt", "shirt");
        db.Garments.Add(g);
        await db.SaveChangesAsync(Ct);

        var note = await garments.AddEvidenceAsync(g.Id, "note", null, "Order 1234: Linen shirt, Navy, Size: L", null, Ct);
        Assert.Equal("L", note.Size);
        Assert.Equal("purchase", Assert.Single(g.AutoFilled, a => a.Field == "size").Source);
        Assert.Equal("L", g.Size);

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
    [InlineData("sneakers", true)]
    [InlineData("belt", true)]
    [InlineData("watch", true)]
    [InlineData("tote bag", false)]
    [InlineData("necklace", false)]
    [InlineData("scarf", false)]
    [InlineData("unknown", false)]
    public void Only_pieces_bought_by_size_are_asked(string category, bool sized) =>
        Assert.Equal(sized, SizeQuestions.IsSized(category));

    [Fact]
    public void A_model_size_only_counts_as_stated_when_the_person_stated_that_size()
    {
        var g = Draft("Shirt", "shirt");
        LabelAi.Apply(g, """{"size":"S","sizeSource":"details"}""", "Two shirts from Uniqlo");
        Assert.Null(g.Size);
        Assert.DoesNotContain("size", g.ConfirmedFields);

        LabelAi.Apply(g, """{"brand":"M","size":"XXL","sizeSource":"details"}""", "M&S sweater, size xxl");
        Assert.Equal("XXL", g.Size);
        Assert.Contains("size", g.ConfirmedFields);
        Assert.Contains("brand", g.ConfirmedFields);

        var other = Draft("Shirt", "shirt");
        LabelAi.Apply(other, """{"brand":"Gap"}""", "a gaping hole in the pocket");
        Assert.DoesNotContain("brand", other.ConfirmedFields);
    }

    [Fact]
    public async Task A_tag_photo_is_only_offered_when_a_model_can_read_it()
    {
        using var store = new TestDb();
        var g = Draft("Oxford shirt", "shirt");
        var (without, _, db) = Service(store);
        await using (db)
        {
            db.Garments.Add(g);
            await db.SaveChangesAsync(Ct);
            var options = Json(await without.DetailAsync(g.Id)).GetProperty("sizeQuestion").GetProperty("options").EnumerateArray().Select(o => o.GetString());
            Assert.DoesNotContain(SizeQuestions.TagOption, options);
            Assert.Contains(SizeQuestions.UnsureOption, options);
        }

        var ai = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cloakroom:Ai:Endpoint"] = "https://ai.example.com/v1", ["Cloakroom:Ai:Key"] = "k", ["Cloakroom:Ai:Model"] = "m",
        }).Build();
        var (with, _, db2) = Service(store, ai);
        await using (db2)
        {
            var options = Json(await with.DetailAsync(g.Id)).GetProperty("sizeQuestion").GetProperty("options").EnumerateArray().Select(o => o.GetString());
            Assert.Contains(SizeQuestions.TagOption, options);

            db2.StyleProfiles.Add(new StyleProfile { OwnerId = Adam, AiOptOut = true });
            await db2.SaveChangesAsync(Ct);
            options = Json(await with.DetailAsync(g.Id)).GetProperty("sizeQuestion").GetProperty("options").EnumerateArray().Select(o => o.GetString());
            Assert.DoesNotContain(SizeQuestions.TagOption, options);
        }
    }

    [Fact]
    public async Task A_piece_with_a_fit_but_no_size_is_still_missing_a_size()
    {
        using var store = new TestDb();
        var (_, sizing, db) = Service(store);
        await using var _ = db;
        var g = Wardrobe.Piece("Gray sweater", "sweater", owner: Adam);
        g.Fit = "good";
        db.Garments.Add(g);
        await db.SaveChangesAsync(Ct);

        var list = Json(await sizing.ListAsync());
        Assert.Equal(1, list.GetProperty("missing").GetProperty("count").GetInt32());
        Assert.Empty(list.GetProperty("unrated").EnumerateArray());
    }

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

    [Theory]
    [InlineData("blue and white striped oxford shirt", null, "Blue and white striped oxford shirt")]
    [InlineData("Blue And White Striped Oxford Shirt", null, "Blue and white striped oxford shirt")]
    [InlineData("Uniqlo Navy Merino Sweater", "Uniqlo", "Uniqlo navy merino sweater")]
    [InlineData("J.Crew Ludlow Blazer", "J.Crew", "J.Crew ludlow blazer")]
    [InlineData("navy J.Crew chinos", "J.Crew", "Navy J.Crew chinos")]
    [InlineData("iPhone pouch", null, "iPhone pouch")]
    public void Made_up_names_are_sentence_case_and_keep_brands(string name, string? brand, string expected) =>
        Assert.Equal(expected, Naming.SentenceCase(name, brand));

    [Fact]
    public void Photo_names_are_sentence_case_but_names_the_person_said_stay_as_said()
    {
        var fromPhoto = new Garment { Category = "unknown" };
        LabelAi.Apply(fromPhoto, """{"name":"blue and white striped oxford shirt","category":"Sneakers"}""", null);
        Assert.Equal("Blue and white striped oxford shirt", fromPhoto.Name);
        Assert.Equal("sneakers", fromPhoto.Category);

        var said = new Garment { Category = "unknown" };
        LabelAi.Apply(said, """{"name":"my lucky shirt"}""", "this is my lucky shirt");
        Assert.Equal("my lucky shirt", said.Name);
    }

    [Fact]
    public void Default_names_are_sentence_case_in_american_english() =>
        Assert.Equal("Navy striped pants", Naming.Default(new Garment { Color = "navy", Pattern = "striped", Category = "pants" }));
}
