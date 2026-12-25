using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Cloakroom.Tests;

public class McpAppTests
{
    private static readonly string Root = FindRoot();

    private static McpServerOptions Options()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddCloakroomMcp();
        return services.BuildServiceProvider().GetRequiredService<IOptions<McpServerOptions>>().Value;
    }

    private static List<Tool> Tools() => [.. Options().ToolCollection!.Select(t => t.ProtocolTool)];

    [Fact]
    public void Every_tool_tells_ChatGPT_whether_it_reads_overwrites_or_reaches_the_web()
    {
        var tools = Tools();
        Assert.True(tools.Count > 70);
        Assert.All(tools, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.Title), t.Name);
            Assert.NotNull(t.Annotations?.ReadOnlyHint);
            Assert.NotNull(t.Annotations?.DestructiveHint);
            Assert.NotNull(t.Annotations?.OpenWorldHint);
            if (t.Annotations!.ReadOnlyHint == true) Assert.False(t.Annotations.DestructiveHint, t.Name);
            foreach (var key in new[] { "openai/toolInvocation/invoking", "openai/toolInvocation/invoked" })
            {
                var text = (string?)t.Meta?[key];
                Assert.False(string.IsNullOrWhiteSpace(text), $"{t.Name} {key}");
                Assert.True(text!.Length <= 64, $"{t.Name} {key}");
            }
            Assert.Equal("oauth2", (string?)t.Meta!["securitySchemes"]![0]!["type"]);
        });
    }

    [Theory]
    [InlineData("delete_garment", false, true, false)]
    [InlineData("revoke_share", false, true, false)]
    [InlineData("decide_photo_revision", false, true, false)]
    [InlineData("update_garment_labels", false, true, false)]
    [InlineData("set_trip_item", false, true, false)]
    [InlineData("redo_catalog_photos", false, false, false)]
    [InlineData("catalog_photo_brief", true, false, false)]
    [InlineData("submit_catalog_photo", false, false, true)]
    [InlineData("save_outfit", false, false, false)]
    [InlineData("add_garment_from_listing", false, false, true)]
    [InlineData("list_garments", true, false, false)]
    [InlineData("render_photo_review", true, false, false)]
    public void Writes_ask_for_confirmation_and_overwrites_are_marked_destructive(string name, bool readOnly, bool destructive, bool openWorld)
    {
        var hints = Tools().Single(t => t.Name == name).Annotations!;
        Assert.Equal(readOnly, hints.ReadOnlyHint);
        Assert.Equal(destructive, hints.DestructiveHint);
        Assert.Equal(openWorld, hints.OpenWorldHint);
    }

    [Fact]
    public void A_write_tool_with_no_entry_is_treated_as_destructive()
    {
        var tool = new Tool { Name = "some_new_write", Title = "New", InputSchema = JsonDocument.Parse("""{"type":"object"}""").RootElement };
        McpApp.Describe(tool);
        Assert.False(tool.Annotations!.ReadOnlyHint);
        Assert.True(tool.Annotations.DestructiveHint);
        Assert.Equal("Updating Cloakroom…", (string?)tool.Meta!["openai/toolInvocation/invoking"]);
    }

    [Theory]
    [InlineData("render_photo_review", McpApp.PhotoReviewUri)]
    [InlineData("render_garments", McpApp.CardsUri)]
    [InlineData("render_packing_list", McpApp.PackingListUri)]
    public void Render_tools_point_at_a_widget_the_server_serves(string name, string uri)
    {
        var options = Options();
        var tool = options.ToolCollection!.Single(t => t.ProtocolTool.Name == name).ProtocolTool;
        Assert.Equal(uri, (string?)tool.Meta!["ui"]!["resourceUri"]);
        Assert.Equal(uri, (string?)tool.Meta["openai/outputTemplate"]);
        var resource = options.ResourceCollection!.Single(r => r.ProtocolResource?.Uri == uri).ProtocolResource!;
        Assert.Equal(McpApp.WidgetMimeType, resource.MimeType);
    }

    [Fact]
    public void Widgets_are_self_contained_and_let_ChatGPT_open_Cloakroom_links()
    {
        var http = new DefaultHttpContext();
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("closet.example");
        var widgets = new CloakroomWidgets(new LinkBuilder(new HttpContextAccessor { HttpContext = http }));
        foreach (var contents in new[] { widgets.PhotoReview(), widgets.Cards(), widgets.PackingList() })
        {
            var html = Assert.IsType<TextResourceContents>(contents).Text;
            Assert.StartsWith("<!doctype html>", html);
            Assert.DoesNotContain("<script src", html);
            Assert.DoesNotContain("<link", html);
            Assert.DoesNotContain("innerHTML", html);
            Assert.Equal(McpApp.WidgetMimeType, contents.MimeType);
            Assert.Equal("https://closet.example", (string?)contents.Meta!["ui"]!["domain"]);
            Assert.Equal("https://closet.example", (string?)contents.Meta["openai/widgetCSP"]!["redirect_domains"]![0]);
            Assert.Empty(contents.Meta["ui"]!["csp"]!["connectDomains"]!.AsArray());
        }
        Assert.Contains("decide_photo_revision", widgets.PhotoReview() is TextResourceContents t ? t.Text : "");
        Assert.Contains("set_trip_item", ((TextResourceContents)widgets.PackingList()).Text);
    }

    [Fact]
    public void Links_use_the_public_origin_over_the_host_a_request_came_in_on()
    {
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [PublicOrigin.Key] = "https://cloakroom.example/ignored/path" }).Build();
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(configuration).BuildServiceProvider() };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("web.internal.example");

        Assert.Equal("https://cloakroom.example", new LinkBuilder(new HttpContextAccessor { HttpContext = http }, configuration).BaseUrl);
        Assert.Equal("https://cloakroom.example", LinkBuilder.Origin(http.Request));
        Assert.Equal("http://web.internal.example", new LinkBuilder(new HttpContextAccessor { HttpContext = http }).BaseUrl);
        Assert.Null(PublicOrigin.Normalize("ftp://cloakroom.example"));
    }

    [Fact]
    public async Task Garment_cards_only_show_the_signed_in_persons_pieces()
    {
        using var store = new TestDb();
        var adam = Guid.NewGuid();
        var mum = Guid.NewGuid();
        var mine = Wardrobe.Piece("Navy crewneck", "knitwear", "navy", brand: "Quince", owner: adam);
        var theirs = Wardrobe.Piece("Red coat", "outerwear", "red", owner: mum);
        using (var seed = store.Open(Guid.Empty))
        {
            seed.Garments.AddRange(mine, theirs);
            await seed.SaveChangesAsync(TestContext.Current.CancellationToken);
        }
        using var db = store.Open(adam);
        var tools = new WidgetTools(null!, null!, db, null!, Links.None, null!);

        var result = await tools.Cards("Knitwear", [mine.Id, theirs.Id]);

        var data = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!.AsObject();
        var card = Assert.Single(data["garments"]!.AsArray())!;
        Assert.Equal("Navy crewneck", (string?)card["name"]);
        Assert.EndsWith($"/#/wardrobe/{mine.Id}", (string?)card["url"]);
        Assert.Equal(theirs.Id.ToString(), (string?)data["missing"]![0]);
        Assert.DoesNotContain("Red coat", ((TextContentBlock)result.Content[0]).Text);
    }

    [Fact]
    public void The_skill_file_matches_what_the_server_sends()
    {
        var file = File.ReadAllText(Path.Combine(Root, "docs/chatgpt/skills/cloakroom/SKILL.md")).ReplaceLineEndings("\n");
        var body = file[(file.IndexOf("\n---\n", 4, StringComparison.Ordinal) + 5)..].Trim();
        Assert.Equal(McpApp.Skill.ReplaceLineEndings("\n").Trim(), body);
        Assert.StartsWith(McpApp.Skill, McpApp.ServerInstructions);
        Assert.Contains(McpSetup.Instructions, McpApp.ServerInstructions);
        var firstParagraph = McpApp.Skill[..McpApp.Skill.IndexOf("\n\n", StringComparison.Ordinal)];
        Assert.True(firstParagraph.Length <= 512, $"{firstParagraph.Length} characters");
    }

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "docs"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Couldn't find the repository root.");
    }
}

// ChatGPT intake and revisions call the same service as the app, so they get the same job kinds and so the same
// catalog pipeline in the worker. Nothing on the MCP side may pick an older local edit.
public class McpIntakeParityTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    private static (GarmentService Garments, WardrobeTools Tools, CloakroomDb Db) Service(TestDb store)
    {
        var db = store.Open(Adam);
        var current = new CurrentAccount { Id = Adam };
        var options = Microsoft.Extensions.Options.Options.Create(new CloakroomOptions());
        var media = new MediaStore(new FakeBlobs());
        var garments = new GarmentService(db, current, media, new JobQueue(new FakeQueues()), Links.None,
            new FakeHttpFactory(new FakeHandler(_ => null)), options, Microsoft.Extensions.Options.Options.Create(new WebIqOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GarmentService>.Instance);
        var photo = new FakeHandler(_ => new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(Png) { Headers = { ContentType = new("image/png") } },
        });
        var fetcher = new McpPhotoFetcher(new FakeHttpFactory(photo), options) { Resolve = (_, _) => Task.FromResult(new[] { System.Net.IPAddress.Parse("93.184.216.34") }) };
        return (garments, new WardrobeTools(garments, db, current, media, Links.None, fetcher, null!), db);
    }

    [Fact]
    public async Task Photo_intake_and_revisions_from_ChatGPT_queue_the_same_jobs_as_the_app()
    {
        using var store = new TestDb();
        var (garments, tools, db) = Service(store);
        await using var _ = db;

        var (fromApp, _) = await garments.CreateDraftAsync([new UploadFile(new MemoryStream(Png), "p.png", "front")], "app-1", null, null, Ct);
        await tools.AddGarmentFromPhoto("chat-1", image_url: "https://img.example/p.png", ct: Ct);
        var intake = await db.Jobs.AsNoTracking().Where(j => j.RequestId == "app-1" || j.RequestId == "mcp:chat-1").ToListAsync(Ct);
        Assert.Equal(["intake", "intake"], intake.Select(j => j.Kind));
        var fromChat = await db.Garments.AsNoTracking().SingleAsync(g => g.Id != fromApp.Id, Ct);

        var appRevision = await garments.RequestRevisionAsync(fromApp.Id, "looser crop", null, "app-2");
        await tools.RequestRevision(fromChat.Id, "looser crop", "chat-2");
        var revise = await db.Jobs.AsNoTracking().Where(j => j.RequestId == "app-2" || j.RequestId == "mcp:chat-2").ToListAsync(Ct);
        Assert.Equal(["revise", "revise"], revise.Select(j => j.Kind));
        var chatRevision = await db.Revisions.AsNoTracking().SingleAsync(r => r.GarmentId == fromChat.Id, Ct);
        Assert.Equal(appRevision.Instruction, chatRevision.Instruction);
        Assert.Null(chatRevision.SourceAssetId);

        // Two redraws already wait up front, so a third is a batch and goes to the background queue.
        await tools.RequestRevision(fromChat.Id, "tighter crop", "chat-3");
        Assert.Equal([false, false, true], await db.Jobs.AsNoTracking().Where(j => j.Kind == "revise").OrderBy(j => j.CreatedAt).Select(j => j.Background).ToListAsync(Ct));
    }

    [Fact]
    public async Task A_piece_ChatGPT_already_labeled_and_drew_skips_labeling_and_has_its_photo_checked_by_intake()
    {
        using var store = new TestDb();
        var (_, tools, db) = Service(store);
        await using var _ = db;

        await tools.AddGarmentFromPhoto("done", image_url: "https://img.example/p.png", name: "Navy linen shirt", category: "shirt", color: "navy",
            pattern: "Solid", brand: "Quince", catalog_image_url: "https://img.example/catalog.png", ct: Ct);
        await tools.AddGarmentFromPhoto("plain", image_url: "https://img.example/p.png", name: "Gray tee", category: "t-shirt", color: "gray", ct: Ct);

        var garments = await db.Garments.AsNoTracking().ToListAsync(Ct);
        var done = garments.Single(g => g.Name == "Navy linen shirt");
        var plain = garments.Single(g => g.Name == "Gray tee");
        Assert.Equal(("solid", "Quince"), (done.Pattern, done.Brand));
        Assert.True(LabelAi.AlreadyLabeled(done, hasTagPhoto: false));
        Assert.False(LabelAi.AlreadyLabeled(done, hasTagPhoto: true));
        Assert.False(LabelAi.AlreadyLabeled(plain, hasTagPhoto: false));

        var intake = await db.Jobs.AsNoTracking().SingleAsync(j => j.RequestId == "mcp:done", Ct);
        Assert.Equal("intake", intake.Kind);
        var revisions = await db.Revisions.AsNoTracking().Where(r => r.GarmentId == done.Id).ToListAsync(Ct);
        var handedIn = CatalogSubmission.WaitingForIntake(revisions, intake.Id);
        Assert.NotNull(handedIn);
        Assert.Equal(1, handedIn.Number);
        Assert.Equal(CatalogSubmission.AssetKind, (await db.Media.AsNoTracking().SingleAsync(m => m.Id == handedIn.SourceAssetId, Ct)).Kind);
        // No separate check job: the intake job checks it, so nothing makes a photo of its own in the meantime.
        Assert.Single(await db.Jobs.AsNoTracking().Where(j => j.GarmentId == done.Id).ToListAsync(Ct));
        Assert.Empty(await db.Revisions.AsNoTracking().Where(r => r.GarmentId == plain.Id).ToListAsync(Ct));
    }

    [Fact]
    public async Task One_photo_of_two_colors_makes_two_pieces_and_only_a_real_repeat_is_a_possible_duplicate()
    {
        using var store = new TestDb();
        var (_, tools, db) = Service(store);
        await using var _ = db;

        await tools.AddGarmentFromPhoto("black", image_url: "https://img.example/p.png", name: "Vuori Ponto Performance Short — Black", color: "Black", ct: Ct);
        await tools.AddGarmentFromPhoto("taupe", image_url: "https://img.example/p.png", name: "Vuori Ponto Performance Short — Light taupe heather", color: "Light taupe heather", ct: Ct);
        await tools.AddGarmentFromPhoto("again", image_url: "https://img.example/p.png", name: "Ponto Performance Short", color: "black", ct: Ct);

        var made = await db.Garments.AsNoTracking().ToListAsync(Ct);
        var black = made.Single(g => g.Name.EndsWith("Black"));
        var taupe = made.Single(g => g.Color == "light taupe heather");
        Assert.Equal("black", black.Color);
        Assert.Contains("color", taupe.ConfirmedFields);
        Assert.Null(taupe.PossibleDuplicateOfId);
        Assert.Equal(black.Id, made.Single(g => g.Name == "Ponto Performance Short").PossibleDuplicateOfId);
    }
}

public class CatalogSubmissionTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

    [Fact]
    public async Task A_photo_from_ChatGPT_is_checked_by_the_same_job_and_a_turned_down_one_changes_nothing()
    {
        using var store = new TestDb();
        var db = store.Open(Adam);
        await using var _ = db;
        var current = new CurrentAccount { Id = Adam };
        var options = Microsoft.Extensions.Options.Options.Create(new CloakroomOptions());
        var media = new MediaStore(new FakeBlobs());
        var garments = new GarmentService(db, current, media, new JobQueue(new FakeQueues()), Links.None,
            new FakeHttpFactory(new FakeHandler(_ => null)), options, Microsoft.Extensions.Options.Options.Create(new WebIqOptions()),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<GarmentService>.Instance);
        var tools = new WardrobeTools(garments, db, current, media, Links.None, null!, null!);
        var (g, _) = await garments.CreateDraftAsync([new UploadFile(new MemoryStream(Png), "p.png", "front")], "app-1", null, null, Ct);
        var before = (await db.Garments.AsNoTracking().SingleAsync(x => x.Id == g.Id, Ct)) is var x0 ? (x0.ApprovedRevisionId, x0.Version, x0.DisplayAssetId) : default;

        var revision = await garments.SubmitCatalogPhotoAsync(g.Id, _ => Task.FromResult<Stream>(new MemoryStream(Png)), "mcp:chat-1", Ct);

        var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.RequestId == "mcp:chat-1", Ct);
        Assert.Equal("revise", job.Kind);
        Assert.True(CatalogSubmission.Is(revision.Instruction));
        Assert.Equal(CatalogSubmission.AssetKind, (await db.Media.AsNoTracking().SingleAsync(m => m.Id == revision.SourceAssetId, Ct)).Kind);
        // The same request_id returns the first hand-in instead of storing another.
        Assert.Equal(revision.Id, (await garments.SubmitCatalogPhotoAsync(g.Id, _ => throw new InvalidOperationException(), "mcp:chat-1", Ct)).Id);

        // The worker turned it down.
        var stored = await db.Revisions.SingleAsync(r => r.Id == revision.Id, Ct);
        stored.Status = RevisionStatus.Discarded;
        stored.Error = "The logo is a plain V";
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();

        var result = System.Text.Json.Nodes.JsonNode.Parse(await tools.SubmitCatalogPhoto(g.Id, "chat-1", image_url: "https://img.example/p.png", ct: Ct))!;
        Assert.False((bool)result["applied"]!);
        Assert.Equal("The logo is a plain V", (string?)result["reasons"]);
        var after = await db.Garments.AsNoTracking().SingleAsync(x => x.Id == g.Id, Ct);
        Assert.Equal(before, (after.ApprovedRevisionId, after.Version, after.DisplayAssetId));
        var detail = System.Text.Json.JsonSerializer.SerializeToNode(await garments.DetailAsync(g.Id))!;
        Assert.DoesNotContain(detail["revisions"]!.AsArray(), r => (string?)r!["instruction"] == CatalogSubmission.Instruction);
    }

    [Fact]
    public void ChatGPT_is_told_how_to_draw_and_hand_in_catalog_photos()
    {
        foreach (var text in new[] { McpApp.Skill, McpSetup.Instructions })
        {
            Assert.Contains("catalog_photo_brief", text);
            Assert.Contains("submit_catalog_photo", text);
            Assert.Contains("up to 3 times", text);
            Assert.Contains("redo_catalog_photos", text);
        }
    }
}
