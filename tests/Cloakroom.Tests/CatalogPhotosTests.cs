using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class CatalogPhotosTests
{
    [Theory]
    [InlineData("chinos", "Ponto Shorts", "shorts")]
    [InlineData("top", "Tie-dye t-shirt", "top")]
    [InlineData("shirt", "White oxford shirt", "shirt")]
    [InlineData("shoes", "Oxford shoes", "shoes")]
    [InlineData("accessory", "Navy grenadine tie", "tie")]
    [InlineData("accessory", "Wayfarer sunglasses", "glasses")]
    [InlineData("outerwear", "Rain shell", "outerwear")]
    [InlineData("dress", "Linen midi", "default")]
    [InlineData("necklace", "Gold Cuban chain", "necklace")]
    [InlineData("ring", "Gold signet", "ring")]
    [InlineData("jewelry", "Silver ring", "ring")]
    [InlineData("earrings", "Pearl studs", "earrings")]
    [InlineData("watch band", "Navy NATO strap", "watch band")]
    [InlineData("accessory", "Apple Watch sport loop", "watch band")]
    [InlineData("watch", "Seiko diver", "watch")]
    [InlineData("shirt", "Band collar shirt", "shirt")]
    [InlineData("pants", "Cuff chinos", "pants")]
    public void Style_comes_from_the_name_first_then_the_category(string category, string name, string expected) =>
        Assert.Equal(expected, CatalogStyles.For(category, name).Key);

    [Fact]
    public void Shirts_are_buttoned_ties_rolled_shoes_paired_and_glasses_angled()
    {
        Assert.Contains("buttoned", CatalogStyles.For("shirt", null).Styling);
        Assert.Contains("spiral", CatalogStyles.For("tie", null).Styling);
        Assert.Contains("pair", CatalogStyles.For("shoes", null).Styling);
        Assert.Contains("slightly to one side", CatalogStyles.For("sunglasses", null).Styling);
    }

    private static CatalogCandidate Shop(ReferenceKind kind, bool? matches = true, int side = 1200) =>
        new(Guid.NewGuid(), true, side, side, Kind: kind, Matches: matches);

    private static CatalogCandidate Own(ReferenceKind kind = ReferenceKind.Unknown, bool original = true) =>
        new(Guid.NewGuid(), false, 3000, 4000, original, kind);

    [Fact]
    public void Exact_packshots_rank_above_own_photos_and_on_model_shots_and_wrong_colorways_are_dropped()
    {
        var packshot = Shop(ReferenceKind.Product);
        var onModel = Shop(ReferenceKind.OnModel);
        var otherColor = Shop(ReferenceKind.Product, matches: false);
        var label = Own(ReferenceKind.Label, original: false);
        var own = Own(ReferenceKind.Product);

        var ranked = CatalogReferences.Rank([onModel, otherColor, label, own, packshot]);

        Assert.Equal([packshot, own, onModel], ranked);
    }

    [Fact]
    public void Next_to_an_own_photo_only_shop_photos_confirmed_as_the_same_colorway_count()
    {
        var unsure = Shop(ReferenceKind.Product, matches: null);
        var own = Own();
        Assert.Equal([own], CatalogReferences.Rank([unsure, own]));
        // With nothing of the owner's, the confirmed listing is all there is.
        Assert.Equal([unsure], CatalogReferences.Rank([unsure]));
    }

    [Fact]
    public void Color_is_held_to_the_official_packshot_then_the_owners_photo()
    {
        var packshot = Shop(ReferenceKind.Product);
        var onModel = Shop(ReferenceKind.OnModel);
        var own = Own();

        Assert.Same(packshot, CatalogReferences.ColorTarget([own, onModel, packshot]));
        Assert.Same(own, CatalogReferences.ColorTarget([onModel, own]));
        Assert.True(CatalogReferences.IsOfficial(packshot));
        Assert.False(CatalogReferences.IsOfficial(onModel));
    }

    [Theory]
    [InlineData("heather gray", true)]
    [InlineData("Black", true)]
    [InlineData("charcoal grey", true)]
    [InlineData("blue-gray", false)]
    [InlineData("warm gray", false)]
    [InlineData("oatmeal", false)]
    [InlineData(null, false)]
    public void Only_hueless_color_names_count_as_neutral(string? color, bool neutral) =>
        Assert.Equal(neutral, CatalogReferences.IsNeutralColor(color));

    [Fact]
    public void Ranking_keeps_one_close_up_at_most()
    {
        var own = Own();
        var detail1 = Shop(ReferenceKind.Detail);
        var detail2 = Shop(ReferenceKind.Detail, side: 900);
        Assert.Equal([own, detail1], CatalogReferences.Rank([detail1, detail2, own]));
    }

    [Fact]
    public void Classification_fills_kinds_and_the_owners_photo_always_matches()
    {
        List<CatalogCandidate> candidates = [Own(), Shop(ReferenceKind.Unknown, matches: null), Shop(ReferenceKind.Unknown, matches: null)];
        var json = """{"images":[{"index":1,"kind":"product","matches":false},{"index":2,"kind":"on_model","matches":true},{"index":9,"kind":"product"}]}""";

        var result = CatalogReferences.Apply(candidates, json);

        Assert.Equal((ReferenceKind.Product, (bool?)true), (result[0].Kind, result[0].Matches));
        Assert.Equal((ReferenceKind.OnModel, (bool?)true), (result[1].Kind, result[1].Matches));
        Assert.Equal(candidates[2], result[2]);
        Assert.Equal(candidates, CatalogReferences.Apply(candidates, "not json"));
    }

    [Fact]
    public void A_sharp_matching_packshot_is_used_instead_of_generating()
    {
        Assert.Equal(CatalogRoute.Shop, CatalogPlan.Choose(Shop(ReferenceKind.Product), hasOwnPhoto: true, canGenerate: true, "Initial catalog edit"));
        // Small archived shop images, owner requests and unverified colorways are redrawn instead.
        Assert.Equal(CatalogRoute.Generate, CatalogPlan.Choose(Shop(ReferenceKind.Product, side: 440), true, true, "Initial catalog edit"));
        Assert.Equal(CatalogRoute.Generate, CatalogPlan.Choose(Shop(ReferenceKind.Product), true, true, "sleeves folded in"));
        Assert.Equal(CatalogRoute.Generate, CatalogPlan.Choose(Shop(ReferenceKind.Product, matches: null), true, true, ""));
        Assert.Equal(CatalogRoute.Generate, CatalogPlan.Choose(Own(), true, true, ""));
    }

    [Fact]
    public void Without_an_image_model_only_an_explicit_cleanup_or_a_clean_shop_photo_is_possible()
    {
        Assert.Equal(CatalogRoute.Cleanup, CatalogPlan.Choose(Own(), hasOwnPhoto: true, canGenerate: false, ""));
        Assert.Equal(CatalogRoute.Shop, CatalogPlan.Choose(Shop(ReferenceKind.Product, matches: null, side: 440), hasOwnPhoto: false, canGenerate: false, ""));
        Assert.Equal(CatalogRoute.Unavailable, CatalogPlan.Choose(Shop(ReferenceKind.OnModel), hasOwnPhoto: false, canGenerate: false, ""));
        Assert.Equal(CatalogRoute.Unavailable, CatalogPlan.Choose(null, false, true, ""));
    }

    private static readonly CatalogItem Shorts = new("chinos", "Ponto Shorts", "Navy", "solid", "Vuori");

    [Fact]
    public void Prompt_names_the_color_only_when_the_reference_is_the_owners_photo()
    {
        var style = CatalogStyles.For(Shorts.Category, Shorts.Name);
        var own = CatalogPrompt.Build(Shorts, style, primaryIsShop: false, references: 1, "Initial catalog edit");
        var shop = CatalogPrompt.Build(Shorts, style, primaryIsShop: true, references: 2, "Initial catalog edit");

        Assert.Contains("(Navy Ponto Shorts, by Vuori)", own);
        Assert.Contains("(Ponto Shorts, by Vuori)", shop);
        Assert.Contains("Image 1 is the main reference", shop);
        Assert.DoesNotContain("Image 1 is the main reference", own);
        Assert.Contains(style.Styling, own);
        Assert.Contains(CatalogPrompt.Background, own);
        Assert.DoesNotContain("owner asked", own);
        // A label like "brown sweatpants" mustn't turn heathered taupe shorts into brown joggers.
        Assert.Contains("outranks the description", own);
        Assert.DoesNotContain("outranks the description", shop);
    }

    [Fact]
    public void Prompt_carries_the_owners_request_and_the_reasons_a_previous_attempt_failed()
    {
        var prompt = CatalogPrompt.Build(Shorts, CatalogStyles.For("shorts", null), false, 1, "Truer navy",
            [new("color", "The shorts came out black."), new("clipped", "The hem touches the edge")]);

        Assert.Contains("The owner asked for this change: \"Truer navy\"", prompt);
        Assert.EndsWith("Fix these problems: The shorts came out black. The hem touches the edge.", prompt);
    }

    [Fact]
    public void A_review_answer_that_cant_be_read_or_is_contradictory_fails()
    {
        Assert.True(CatalogReview.Parse("""{"pass":true,"problems":[]}""").Pass);
        Assert.False(CatalogReview.Parse("""{"pass":true,"problems":[{"code":"color","detail":"Too dark"}]}""").Pass);
        var unreadable = CatalogReview.Parse("Looks great!");
        Assert.False(unreadable.Pass);
        Assert.NotEmpty(unreadable.Problems);
        Assert.NotEmpty(CatalogReview.Parse("""{"pass":false}""").Problems);
    }

    [Fact]
    public void Pixel_checks_catch_a_kept_background_a_clipped_item_and_a_tiny_item()
    {
        Assert.Empty(CatalogReview.Check(new(8, 6, 0.3, true, false)));
        Assert.Equal(["background"], CatalogReview.Check(new(80, 6, 0.3, true, false)).Select(p => p.Code));
        Assert.Equal(["background"], CatalogReview.Check(new(10, 45, 0.3, true, false)).Select(p => p.Code));
        Assert.Equal(["clipped"], CatalogReview.Check(new(8, 6, 0.3, true, true)).Select(p => p.Code));
        Assert.Equal(["framing"], CatalogReview.Check(new(8, 6, 0.01, true, false)).Select(p => p.Code));
        // A noticeable shade shift is minor; navy that came back nearly black is a color problem; ordinary lighting differences are neither.
        Assert.Equal(["shade"], CatalogReview.Check(new(8, 6, 0.3, true, false, ColorDelta: 18)).Select(p => p.Code));
        Assert.Equal(["color"], CatalogReview.Check(new(8, 6, 0.3, true, false, ColorDelta: 30)).Select(p => p.Code));
        Assert.Empty(CatalogReview.Check(new(8, 6, 0.3, true, false, ColorDelta: 5)));
    }

    private sealed class FakeStudio : ICatalogStudio
    {
        public readonly Queue<byte[]?> Images = new();
        public readonly Queue<CatalogMetrics> Metrics = new();
        public readonly Queue<CatalogVerdict?> Verdicts = new();
        public readonly List<string> Prompts = [];
        public int Reviews;

        public Task<byte[]?> GenerateAsync(string prompt, CancellationToken ct)
        {
            Prompts.Add(prompt);
            return Task.FromResult(Images.Count > 0 ? Images.Dequeue() : [1]);
        }

        public CatalogMetrics Inspect(byte[] image) => Metrics.Count > 0 ? Metrics.Dequeue() : new(5, 5, 0.3, true, false);

        public Task<CatalogVerdict?> ReviewAsync(byte[] image, CancellationToken ct)
        {
            Reviews++;
            return Task.FromResult(Verdicts.Count > 0 ? Verdicts.Dequeue() : new CatalogVerdict(true, []));
        }
    }

    private static string Prompt(IReadOnlyList<CatalogProblem>? problems) =>
        problems is null ? "first" : "retry: " + string.Join(", ", problems.Select(p => p.Code));

    private static Task<CatalogOutcome> Run(FakeStudio studio) => CatalogRun.RunAsync(studio, Prompt, () => true, default);

    [Fact]
    public async Task A_rejected_attempt_is_retried_with_its_problems_and_the_passing_one_comes_back()
    {
        var studio = new FakeStudio();
        studio.Images.Enqueue([1]);
        studio.Images.Enqueue([2]);
        studio.Verdicts.Enqueue(new(false, [new("invented_detail", "Added a chest pocket")]));

        var outcome = await Run(studio);

        Assert.True(outcome.Passed);
        Assert.True(outcome.Reviewed);
        Assert.Equal([2], outcome.Image);
        Assert.Equal(["first", "retry: invented_detail"], studio.Prompts);
    }

    [Fact]
    public async Task A_kept_background_is_retried_without_paying_for_a_review()
    {
        var studio = new FakeStudio();
        studio.Metrics.Enqueue(new(90, 40, 0.5, true, false));

        var outcome = await Run(studio);

        Assert.True(outcome.Passed);
        Assert.Equal(1, studio.Reviews);
        Assert.Equal("retry: background", studio.Prompts[1]);
    }

    [Fact]
    public async Task When_every_attempt_fails_nothing_is_offered_as_a_catalog_photo()
    {
        var studio = new FakeStudio();
        for (var i = 0; i < 3; i++) studio.Verdicts.Enqueue(new(false, [new("color", "Came out black")]));

        var outcome = await Run(studio);

        Assert.False(outcome.Passed);
        Assert.Null(outcome.Image);
        Assert.Equal(CatalogRun.MaxAttempts, outcome.Attempts);
        Assert.Equal("color", Assert.Single(outcome.Problems).Code);
        Assert.Contains("Came out black", CatalogRun.Describe(outcome.Problems));
    }

    [Fact]
    public async Task Running_out_of_allowance_stops_and_says_so()
    {
        var studio = new FakeStudio();
        studio.Images.Enqueue([1]);
        studio.Images.Enqueue(null);
        studio.Verdicts.Enqueue(new(false, [new("clipped", "Cut off")]));

        var outcome = await Run(studio);

        Assert.False(outcome.Passed);
        Assert.True(outcome.OutOfBudget);
        Assert.Equal(1, outcome.Attempts);
    }

    [Fact]
    public async Task An_image_that_passed_the_pixel_checks_but_couldnt_be_reviewed_comes_back_marked_unreviewed()
    {
        var studio = new FakeStudio();
        studio.Verdicts.Enqueue(null);

        var outcome = await Run(studio);

        Assert.True(outcome.Passed);
        Assert.False(outcome.Reviewed);
    }

    [Fact]
    public async Task Retries_stop_when_the_job_runs_out_of_time()
    {
        var studio = new FakeStudio();
        studio.Verdicts.Enqueue(new(false, [new("color", "Too dark")]));

        var outcome = await CatalogRun.RunAsync(studio, Prompt, () => false, default);

        Assert.False(outcome.Passed);
        Assert.Equal(1, outcome.Attempts);
    }

    [Fact]
    public void Texture_shade_and_wrinkles_are_minor_and_everything_else_blocks()
    {
        Assert.True(new CatalogProblem("texture", "Flat where the reference is heathered").Minor);
        Assert.True(new CatalogProblem("shade", "").Minor);
        Assert.True(new CatalogProblem("wrinkles", "").Minor);
        foreach (var code in new[] { "wrong_item", "color", "invented_detail", "clipped", "background" })
            Assert.False(new CatalogProblem(code, "").Minor);
    }

    [Fact]
    public async Task On_the_last_attempt_the_best_candidate_with_only_minor_problems_is_kept()
    {
        var studio = new FakeStudio();
        for (var i = 1; i <= 3; i++) studio.Images.Enqueue([(byte)i]);
        studio.Verdicts.Enqueue(new(false, [new("texture", "Flat solid taupe"), new("shade", "Slightly warm")]));
        studio.Verdicts.Enqueue(new(false, [new("texture", "Flat solid taupe")]));
        studio.Verdicts.Enqueue(new(false, [new("color", "Came out brown")]));

        var outcome = await Run(studio);

        Assert.True(outcome.Passed);
        Assert.Equal([2], outcome.Image);
        Assert.Equal(3, outcome.Attempts);
        Assert.Equal("texture", Assert.Single(outcome.Problems).Code);
        // Minor findings still go into the next attempt.
        Assert.Equal("retry: texture, shade", studio.Prompts[1]);
    }

    [Fact]
    public async Task A_blocking_problem_is_never_accepted_even_on_the_last_attempt()
    {
        var studio = new FakeStudio();
        for (var i = 0; i < 3; i++) studio.Verdicts.Enqueue(new(false, [new("texture", "Flat"), new("invented_detail", "Added a pocket")]));

        var outcome = await Run(studio);

        Assert.False(outcome.Passed);
    }

    [Fact]
    public async Task Progress_reports_each_attempt_and_check()
    {
        var studio = new FakeStudio();
        studio.Verdicts.Enqueue(new(false, [new("clipped", "Cut off")]));
        var steps = new List<CatalogStep>();

        await CatalogRun.RunAsync(studio, Prompt, () => true, default, progress: s => { steps.Add(s); return Task.CompletedTask; });

        Assert.Equal(["Making attempt 1 of 3", "Checking", "Making attempt 2 of 3", "Checking"], steps.Select(s => s.Stage));
        Assert.True(steps.Select(s => s.Percent).SequenceEqual(steps.Select(s => s.Percent).Order()));
        Assert.All(steps, s => Assert.InRange(s.Percent, 1, 99));
    }

    [Fact]
    public void A_sibling_is_the_same_product_in_another_color()
    {
        var target = new CatalogSibling(Guid.NewGuid(), Guid.Empty, "shorts", "Vuori Kore Short Oatmeal Heather", "Vuori", null, "oatmeal");
        var black = new CatalogSibling(Guid.NewGuid(), Guid.NewGuid(), "shorts", "Vuori Kore Short Black", "Vuori", null, "black");
        var other = new CatalogSibling(Guid.NewGuid(), Guid.NewGuid(), "shorts", "Vuori Banks Short", "Vuori", null, "navy");
        var tee = new CatalogSibling(Guid.NewGuid(), Guid.NewGuid(), "t-shirt", "Vuori Kore Tee Black", "Vuori", null, "black");
        var brand = new CatalogSibling(Guid.NewGuid(), Guid.NewGuid(), "shorts", "Kore Short Taupe", "Lululemon", null, "taupe");

        Assert.Equal(black.GarmentId, CatalogSiblings.Pick(target, [other, tee, brand, black])?.GarmentId);
        Assert.Null(CatalogSiblings.Pick(target, [other, tee, brand]));
        // A matching style code is enough on its own.
        var coded = target with { StyleCode = "M1234", Name = "Shorts" };
        var match = other with { StyleCode = "m1234" };
        Assert.Equal(match.GarmentId, CatalogSiblings.Pick(coded, [black, match])?.GarmentId);
    }
}

public class CatalogRedoTests
{
    private static readonly Guid Adam = Guid.NewGuid();

    private static (CatalogRedoService Redo, CloakroomDb Db) Service(TestDb store, int imageLimit = 300, bool imageModel = true)
    {
        var db = store.Open(Adam);
        var current = new CurrentAccount { Id = Adam };
        var options = Options.Create(new CloakroomOptions());
        var garments = new GarmentService(db, current, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")), new JobQueue(new FakeQueues()), Links.None,
            new FakeHttpFactory(new FakeHandler(_ => null)), options, Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Cloakroom:Ai:ImageEndpoint"] = imageModel ? "https://ai.example/openai/v1" : null,
            ["Cloakroom:Ai:ImageKey"] = imageModel ? "key" : null,
            ["Cloakroom:Ai:MonthlyImageLimit"] = imageLimit.ToString(),
        }).Build();
        var budget = new AiBudget(new NoUsage(), db, config, TimeProvider.System, new ServiceCollection().BuildServiceProvider(), NullLogger<AiBudget>.Instance);
        return (new CatalogRedoService(db, garments, budget, config, options), db);
    }

    private static Garment Piece(CloakroomDb db, string name, GarmentStatus status = GarmentStatus.Active, bool photo = true)
    {
        var g = Wardrobe.Piece(name, "shirt", owner: Adam);
        g.Status = status;
        if (photo)
        {
            var asset = new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "original", BlobName = $"{g.Id}/o", ContentType = "image/jpeg" };
            db.Media.Add(asset);
            g.OriginalAssetId = asset.Id;
        }
        db.Garments.Add(g);
        return g;
    }

    [Fact]
    public async Task Bulk_redo_skips_pieces_with_a_new_photo_one_in_progress_no_photo_or_archived_and_keeps_approved_photos()
    {
        using var store = new TestDb();
        var (redo, db) = Service(store);
        await using var _ = db;
        var oldPhoto = Piece(db, "Old photo");
        var approved = new PhotoRevision { OwnerId = Adam, GarmentId = oldPhoto.Id, Number = 1, Instruction = "Initial catalog edit", Status = RevisionStatus.Approved, Method = CatalogMethod.Cleanup };
        db.Revisions.Add(approved);
        oldPhoto.ApprovedRevisionId = approved.Id;
        var done = Piece(db, "Already done");
        db.Revisions.Add(new PhotoRevision { OwnerId = Adam, GarmentId = done.Id, Number = 1, Instruction = "x", Status = RevisionStatus.Ready, Method = CatalogMethod.Generated });
        var busy = Piece(db, "Busy");
        db.Revisions.Add(new PhotoRevision { OwnerId = Adam, GarmentId = busy.Id, Number = 1, Instruction = "x", Status = RevisionStatus.Pending });
        Piece(db, "No photo", photo: false);
        Piece(db, "Archived", GarmentStatus.Archived);
        await db.SaveChangesAsync();

        var result = Json(await redo.RedoAsync(null, "bulk"));

        Assert.Equal(1, result.GetProperty("queued").GetInt32());
        Assert.Equal(oldPhoto.Id, result.GetProperty("items")[0].GetProperty("id").GetGuid());
        var revisions = db.Revisions.Where(r => r.GarmentId == oldPhoto.Id).OrderBy(r => r.Number).ToList();
        Assert.Equal([RevisionStatus.Approved, RevisionStatus.Pending], revisions.Select(r => r.Status));
        Assert.Equal(approved.Id, db.Garments.Single(g => g.Id == oldPhoto.Id).ApprovedRevisionId);

        // Running it again while that version is being made doesn't queue a second one.
        Assert.Equal(0, Json(await redo.RedoAsync(null, "bulk")).GetProperty("queued").GetInt32());
        Assert.Equal(2, db.Revisions.Count(r => r.GarmentId == oldPhoto.Id));
    }

    [Fact]
    public async Task Redo_queues_only_as_many_as_the_months_image_allowance_covers()
    {
        using var store = new TestDb();
        var (redo, db) = Service(store, imageLimit: 2 * CatalogRedoService.ImagesPerPhoto + 1);
        await using var _ = db;
        for (var i = 0; i < 5; i++) Piece(db, $"Shirt {i}");
        await db.SaveChangesAsync();

        var result = Json(await redo.RedoAsync(null, "bulk"));

        Assert.Equal(2, result.GetProperty("queued").GetInt32());
        Assert.Equal(3, result.GetProperty("remaining").GetInt32());
    }

    [Fact]
    public async Task Redo_tool_results_link_each_piece_by_its_garment_id()
    {
        using var store = new TestDb();
        var (redo, db) = Service(store);
        await using var _ = db;
        var shirt = Piece(db, "Shirt");
        await db.SaveChangesAsync();

        using var doc = System.Text.Json.JsonDocument.Parse(await new CatalogTools(redo, Links.None).Redo("r1", [shirt.Id]));
        var item = doc.RootElement.GetProperty("items")[0];

        Assert.Equal(shirt.Id, item.GetProperty("id").GetGuid());
        Assert.Equal(Links.None.Garment(shirt.Id), item.GetProperty("url").GetString());
        Assert.EndsWith("/#/review", doc.RootElement.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Redo_is_refused_without_an_image_model()
    {
        using var store = new TestDb();
        var (redo, db) = Service(store, imageModel: false);
        await using var _ = db;
        var g = Piece(db, "Shirt");
        await db.SaveChangesAsync();

        var ex = await Assert.ThrowsAsync<ServiceException>(() => redo.RedoAsync([g.Id], "one"));
        Assert.Equal(409, ex.Status);
    }

    private sealed class NoUsage : IAiUsageStore
    {
        public Task<int?> TryIncrementAsync(string month, string kind, int limit, CancellationToken ct) => Task.FromResult<int?>(1);
        public Task<bool> ClaimWarningAsync(string month, string kind, int threshold, CancellationToken ct) => Task.FromResult(false);
        public Task<Dictionary<string, int>> ReadAsync(string month, CancellationToken ct) => Task.FromResult(new Dictionary<string, int>());
    }

    private static System.Text.Json.JsonElement Json(object value) => System.Text.Json.JsonSerializer.SerializeToElement(value);
}

public class CatalogBriefTests
{
    private static readonly Guid Adam = Guid.NewGuid();

    private static MediaAsset Asset(Garment g, string kind, int minutes, string? view = null) => new()
    {
        OwnerId = Adam, GarmentId = g.Id, Kind = kind, View = view, BlobName = $"{g.Id}/{minutes}", ContentType = "image/jpeg",
        Width = 1200, Height = 1200, CreatedAt = DateTimeOffset.UnixEpoch.AddMinutes(minutes),
    };

    [Fact]
    public void References_put_the_persons_photo_first_then_their_colorway_and_drop_tags_and_unconfirmed_shop_photos()
    {
        var g = Wardrobe.Piece("Kore Short", "shorts", color: "oatmeal", brand: "Vuori", owner: Adam);
        var original = Asset(g, "original", 0);
        var tag = Asset(g, "view", 1, "tag");
        var back = Asset(g, "view", 2, "back");
        var otherColor = Asset(g, "listing", 3);
        var chosen = Asset(g, "listing", 4);
        var colorway = Asset(g, "listing", 5);
        g.OriginalAssetId = original.Id;
        g.ListingAssetId = chosen.Id;
        MediaAsset[] media = [colorway, chosen, otherColor, back, tag, original];

        Assert.Equal([original.Id, back.Id], CatalogSources.Order(g, media, null).Select(m => m.Id));
        g.MatchStatus = "confirmed";
        Assert.Equal([original.Id, back.Id, colorway.Id, chosen.Id, otherColor.Id], CatalogSources.Order(g, media, [colorway.Id]).Select(m => m.Id));
        Assert.Equal([original.Id, back.Id, chosen.Id, otherColor.Id, colorway.Id], CatalogSources.Order(g, media, null).Select(m => m.Id));
    }

    [Fact]
    public void The_brief_uses_the_workers_prompt_its_colorway_photo_the_sibling_for_layout_and_earlier_failures()
    {
        var g = Wardrobe.Piece("Kore Short", "shorts", color: "oatmeal", brand: "Vuori", owner: Adam);
        g.Presentation = "flat";
        var original = Asset(g, "original", 0);
        var chosen = Asset(g, "listing", 1);
        g.OriginalAssetId = original.Id;
        g.ListingAssetId = chosen.Id;
        g.MatchStatus = "confirmed";
        var sibling = new CatalogSibling(Guid.NewGuid(), Guid.NewGuid(), "shorts", "Kore Short", "Vuori", null, "charcoal");
        PhotoRevision[] revisions =
        [
            new() { OwnerId = Adam, GarmentId = g.Id, Number = 1, Instruction = CatalogPlan.RedoInstruction, Status = RevisionStatus.Failed,
                Error = "Couldn't make a catalog photo: The drawcord bow is missing. Keep the original or ask for another version." },
            new() { OwnerId = Adam, GarmentId = g.Id, Number = 2, Instruction = ShopCutout.Instruction, Status = RevisionStatus.Discarded, Error = "Busy shop backdrop" },
        ];

        var brief = CatalogBrief.Build(g, [original, chosen], sibling, revisions);

        // Unclassified, the person's photo leads and the chosen shop photo of their colorway follows; the sibling takes the third slot.
        Assert.Equal([original.Id, chosen.Id], brief.References.Select(r => r.AssetId));
        Assert.Equal(sibling.AssetId, brief.Sibling?.AssetId);
        Assert.Equal(["The drawcord bow is missing"], brief.Pitfalls);
        var expected = CatalogPrompt.Build(new CatalogItem("shorts", "Kore Short", "oatmeal", null, "Vuori", "flat"), CatalogStyles.For("shorts", "Kore Short"),
            primaryIsShop: false, references: 3, null, [new("other", "The drawcord bow is missing")], sibling: true);
        Assert.Equal(expected, brief.Prompt);
        Assert.StartsWith("Image 1, the person's own photo", brief.ColorTarget);
        Assert.Contains("Never take color or texture from image 3", brief.ColorTarget);
        Assert.Equal(chosen.Id, Assert.Single(brief.ListingImages).AssetId);
    }

    private sealed class HandedIn(CatalogVerdict? verdict) : ICatalogStudio
    {
        public int Generated;
        public Task<byte[]?> GenerateAsync(string prompt, CancellationToken ct) => Task.FromResult(Generated++ == 0 ? new byte[] { 7 } : null);
        public CatalogMetrics Inspect(byte[] image) => new(5, 5, 0.3, true, false);
        public Task<CatalogVerdict?> ReviewAsync(byte[] image, CancellationToken ct) => Task.FromResult(verdict);
    }

    // A submitted photo runs through CatalogRun once, as one attempt, and only a different item or extra objects turn it down.
    [Fact]
    public async Task A_submitted_photo_gets_one_check_and_only_the_wrong_item_or_extra_objects_turn_it_down()
    {
        static Task<CatalogOutcome> Check(ICatalogStudio studio) => CatalogRun.RunAsync(studio, _ => "p", () => false, default, maxAttempts: 1, blocks: CatalogRun.BlocksHandedIn);

        var wrong = new HandedIn(new(false, [new("wrong_item", "Long pants, the references are shorts")]));
        var outcome = await Check(wrong);
        Assert.Null(outcome.Image);
        Assert.Equal(1, wrong.Generated);
        Assert.Equal("Long pants, the references are shorts", CatalogRun.Describe(outcome.Problems));

        Assert.Null((await Check(new HandedIn(new(false, [new("extra_objects", "A hand holds it")])))).Image);

        var heather = await Check(new HandedIn(new(false, [new("texture", "Flatter than the heathered reference")])));
        Assert.Equal([7], heather.Image);
        Assert.True(heather.Reviewed);

        // ChatGPT's color and arrangement are trusted, even where the check would sink an attempt made here.
        Assert.Equal([7], (await Check(new HandedIn(new(false, [new("color", "Taupe made browner")])))).Image);
        Assert.Equal([7], (await Check(new HandedIn(new(false, [new("styling", "Arranged differently")])))).Image);

        var unchecked_ = await Check(new HandedIn(null));
        Assert.False(unchecked_.Reviewed);
    }

    [Fact]
    public void One_catalog_photo_per_piece_unless_asked()
    {
        var g = Wardrobe.Piece("Navy tee", "t-shirt");
        Assert.Equal(CatalogPhotoState.Needed, CatalogProgress.Of(g, [], intakeRunning: false));
        Assert.Equal(CatalogPhotoState.Making, CatalogProgress.Of(g, [], intakeRunning: true));

        var making = new PhotoRevision { GarmentId = g.Id, Number = 1, Instruction = "Initial catalog edit", Status = RevisionStatus.Pending };
        Assert.Equal(CatalogPhotoState.Making, CatalogProgress.Of(g, [making], intakeRunning: false));
        // A ChatGPT hand-in still being checked doesn't stop the brief: only Cloakroom's own work in progress does.
        var handedIn = new PhotoRevision { GarmentId = g.Id, Number = 1, Instruction = CatalogSubmission.Instruction, Status = RevisionStatus.Pending };
        Assert.Equal(CatalogPhotoState.Needed, CatalogProgress.Of(g, [handedIn], intakeRunning: false));

        var made = new PhotoRevision { GarmentId = g.Id, Number = 2, Instruction = "Initial catalog edit", Status = RevisionStatus.Approved, Method = CatalogMethod.Generated };
        g.ApprovedRevisionId = made.Id;
        Assert.Equal(CatalogPhotoState.Made, CatalogProgress.Of(g, [made], intakeRunning: false));
        made.Method = CatalogMethod.Cleanup;
        Assert.Equal(CatalogPhotoState.Needed, CatalogProgress.Of(g, [made], intakeRunning: false));
        g.UseOriginal = true;
        Assert.Equal(CatalogPhotoState.Made, CatalogProgress.Of(g, [made], intakeRunning: false));
    }
}
