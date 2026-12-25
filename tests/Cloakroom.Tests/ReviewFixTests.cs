using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class ReviewFixTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (GarmentService Garments, ListingService Listings, CloakroomDb Db) Service(TestDb store, Guid owner, string? webIqKey = null)
    {
        var db = store.Open(owner);
        var current = new CurrentAccount { Id = owner };
        var webIq = Options.Create(new WebIqOptions { Key = webIqKey });
        var garments = new GarmentService(db, current, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")), new JobQueue(new FakeQueues()), Links.None,
            new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()), webIq, NullLogger<GarmentService>.Instance);
        return (garments, new ListingService(db, current, garments, Links.None, webIq), db);
    }

    private static async Task<Garment> AddAsync(CloakroomDb db, Garment g)
    {
        db.Garments.Add(g);
        await db.SaveChangesAsync(Ct);
        return g;
    }

    [Fact]
    public async Task Packing_lists_come_across_in_an_export_with_their_garments_remapped()
    {
        using var store = new TestDb();
        var (adamGarments, _, adamDb) = Service(store, Adam);
        await using (adamDb)
        {
            adamDb.Accounts.AddRange(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" },
                new Account { Id = Other, Email = "sam@example.com", DisplayName = "Sam" });
            var boots = await AddAsync(adamDb, Wardrobe.Piece("Hiking boots", "hiking boots", owner: Adam));
            adamDb.PackingLists.Add(new PackingList
            {
                OwnerId = Adam, Name = "Camping",
                Items = [new() { OwnerId = Adam, Label = "Boots", GarmentId = boots.Id }, new() { OwnerId = Adam, Label = "Head torch", Order = 1 }],
            });
            await adamDb.SaveChangesAsync(Ct);
        }

        using var zip = new MemoryStream();
        var (exporter, _, exportDb) = Service(store, Adam);
        await using (exportDb) await exporter.WriteExportAsync(zip, Ct);
        zip.Position = 0;

        var (importer, _, db) = Service(store, Other);
        await using var _ = db;
        await importer.ImportAsync(zip, Ct);

        var list = await db.PackingLists.Include(l => l.Items).SingleAsync(Ct);
        var garment = await db.Garments.SingleAsync(Ct);
        Assert.Equal(Other, list.OwnerId);
        Assert.Equal("Camping", list.Name);
        Assert.All(list.Items, i => Assert.Equal(Other, i.OwnerId));
        Assert.Equal(garment.Id, list.Items.Single(i => i.Label == "Boots").GarmentId);
        Assert.Null(list.Items.Single(i => i.Label == "Head torch").GarmentId);
        // Adam's own list is untouched.
        await using var adamAgain = store.Open(Adam);
        Assert.Single(await adamAgain.PackingLists.ToListAsync(Ct));
    }

    [Fact]
    public async Task Two_people_can_use_the_same_request_id_without_seeing_each_others_garments()
    {
        using var store = new TestDb();
        var (_, adamListings, adamDb) = Service(store, Adam);
        var (_, samListings, samDb) = Service(store, Other);
        await using var _ = adamDb;
        await using var __ = samDb;

        var adams = await adamListings.CreateFromLinksAsync(["https://www.onequince.com/products/silk-shirt"], "shared", Ct);
        var sams = await samListings.CreateFromLinksAsync(["https://www.onequince.com/products/wool-coat"], "shared", Ct);
        var adamReplay = await adamListings.CreateFromLinksAsync(["https://www.onequince.com/products/silk-shirt"], "shared", Ct);

        Assert.NotEqual(adams[0].Id, sams[0].Id);
        Assert.False(sams[0].Duplicate);
        Assert.Equal(adams, adamReplay);
        Assert.Equal(sams[0].Id, (await samDb.Garments.SingleAsync(Ct)).Id);

        // A lookup's request id is per person too: Sam reusing Adam's doesn't hit "already used for something else".
        foreach (var db in new[] { adamDb, samDb })
        {
            foreach (var job in await db.Jobs.ToListAsync(Ct)) job.Status = JobStatus.Succeeded;
            await db.SaveChangesAsync(Ct);
        }
        await adamListings.FindAsync(adams[0].Id, null, "find-1", ct: Ct);
        var samLookup = await samListings.FindAsync(sams[0].Id, null, "find-1", ct: Ct);
        Assert.NotNull(samLookup.Id);
        var samJob = await samDb.Jobs.SingleAsync(j => j.Id == samLookup.Id, Ct);
        Assert.Equal(("find-1", sams[0].Id), (samJob.RequestId, samJob.GarmentId));
    }

    [Fact]
    public void Tracking_parameters_go_and_variant_parameters_stay()
    {
        Assert.Equal(
            Listings.NormalizeUrl("https://www.onequince.com/products/crew?variant=2"),
            Listings.NormalizeUrl("https://onequince.com/products/crew?utm_source=mail&variant=2&gclid=abc"));
        Assert.NotEqual(
            Listings.NormalizeUrl("https://www.onequince.com/products/crew?variant=1"),
            Listings.NormalizeUrl("https://www.onequince.com/products/crew?variant=2"));
    }

    [Fact]
    public async Task Owning_one_size_doesnt_block_importing_another_size_of_the_same_product()
    {
        using var store = new TestDb();
        var (_, listings, db) = Service(store, Adam);
        await using var _ = db;
        var medium = new OrderItem("Cotton Crew Tee", "https://www.onequince.com/products/tee?variant=1", null, "M", null, null, null, 1);

        await listings.ImportOrderAsync(new OrderInput("Quince", null, null, [medium], "first"), Ct);
        var second = await listings.ImportOrderAsync(new OrderInput("Quince", null, null, [
            medium with { ProductUrl = "https://www.onequince.com/products/tee?variant=2", Size = "L" },
            medium with { ProductUrl = "https://www.onequince.com/products/tee?variant=1&utm_medium=email" },
        ], "second"), Ct);

        Assert.Equal([false, true], second.Select(g => g.Duplicate));
    }

    [Fact]
    public async Task Two_links_in_one_batch_that_differ_only_by_tracking_make_one_garment()
    {
        using var store = new TestDb();
        var (_, listings, db) = Service(store, Adam);
        await using var _ = db;

        var made = await listings.CreateFromLinksAsync([
            "https://www.onequince.com/products/silk-shirt?utm_source=mail",
            "https://www.onequince.com/products/silk-shirt?utm_source=chatgpt",
        ], "links-1", Ct);

        Assert.Equal([false, true], made.Select(g => g.Duplicate));
        Assert.Equal(made[0].Id, made[1].Id);
        Assert.Equal(1, await db.Garments.CountAsync(Ct));
    }

    [Fact]
    public void A_page_with_only_a_title_isnt_a_listing()
    {
        Assert.False(Listings.IsUsable(null));
        Assert.False(Listings.IsUsable(new ListingInfo { Url = "https://shop.example/p", Name = "Sign in" }));
        Assert.True(Listings.IsUsable(new ListingInfo { Url = "https://shop.example/p", Name = "Tee", Images = ["https://shop.example/tee.jpg"] }));
        Assert.True(Listings.IsUsable(new ListingInfo { Url = "https://shop.example/p", Name = "Tee", Price = "30.00" }));
        Assert.True(Listings.IsUsable(new ListingInfo { Url = "https://shop.example/p", Sku = "T-1" }));
    }

    [Fact]
    public void A_replay_matches_only_its_own_item_jobs()
    {
        Assert.True(ListingService.IsItemOf("order#0", "order"));
        Assert.True(ListingService.IsItemOf("order#12", "order"));
        Assert.False(ListingService.IsItemOf("order", "order"));
        Assert.False(ListingService.IsItemOf("order#", "order"));
        Assert.False(ListingService.IsItemOf("order#0#1", "order"));
        Assert.False(ListingService.IsItemOf("order#abc", "order"));
        Assert.False(ListingService.IsItemOf("orders#1", "order"));
        Assert.True(ListingService.IsItemOf("order#0#1", "order#0"));
    }

    [Fact]
    public async Task Replaying_a_request_doesnt_pick_up_another_requests_drafts()
    {
        using var store = new TestDb();
        var (_, listings, db) = Service(store, Adam);
        await using var _ = db;

        var nested = await listings.CreateFromLinksAsync(["https://www.onequince.com/products/linen-shirt"], "order#0", Ct);
        var plain = await listings.CreateFromLinksAsync(["https://www.onequince.com/products/wool-coat"], "order", Ct);

        Assert.Single(plain);
        Assert.NotEqual(nested[0].Id, plain[0].Id);
        Assert.Equal(plain, await listings.CreateFromLinksAsync(["https://www.onequince.com/products/wool-coat"], "order", Ct));
    }

    [Theory]
    [InlineData("Silk bow tie", "bow tie")]
    [InlineData("Merino running shoes", "running shoes")]
    [InlineData("Linen shirt dress", "dress")]
    [InlineData("Mongolian cashmere crewneck sweater", "sweater")]
    public void The_most_specific_category_wins(string title, string category) =>
        Assert.Equal(category, Listings.CategoryFromText(title));

    [Fact]
    public void Trousers_and_slacks_are_bottoms() =>
        Assert.Equal(["bottom", "bottom", "bottom"], new[] { Slots.ForCategory("trousers"), Slots.ForCategory("trouser"), Slots.ForCategory("wool dress slacks") });

    [Fact]
    public void A_bow_tie_is_an_accessory_slot() =>
        Assert.Equal(["accessory", "accessory"], new[] { Slots.ForCategory("bow tie"), Slots.ForCategory("silk bow tie") });

    [Fact]
    public async Task Asking_for_the_web_search_again_clears_the_earlier_search()
    {
        using var store = new TestDb();
        var (garments, _, db) = Service(store, Adam, webIqKey: "key");
        await using var _ = db;
        var g = Wardrobe.Piece("Cashmere crewneck", "sweater", brand: "Quince", owner: Adam);
        g.WebSearchKey = Listings.Fingerprint(g);
        g.PendingQuestion = Listings.AskQuestion;
        g.PendingOptions = Listings.AskOptions(true);
        await AddAsync(db, g);
        // A free lookup is already waiting. It doesn't cover the paid search the person just asked for.
        db.Jobs.Add(new Job { OwnerId = Adam, Kind = "listing", GarmentId = g.Id, RequestId = "free" });
        await db.SaveChangesAsync(Ct);

        await garments.AnswerQuestionAsync(g.Id, "web");

        Assert.Null((await db.Garments.SingleAsync(Ct)).WebSearchKey);
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.Kind == "listing-web" && j.Status == JobStatus.Queued, Ct));
    }

    [Fact]
    public async Task Picking_a_result_while_a_lookup_runs_queues_one_for_the_pick()
    {
        using var store = new TestDb();
        var (garments, _, db) = Service(store, Adam);
        await using var _ = db;
        var g = await AddAsync(db, Wardrobe.Piece("Silk shirt", "shirt", brand: "Quince", owner: Adam));
        var first = new Evidence { OwnerId = Adam, GarmentId = g.Id, Kind = "url", Url = "https://www.onequince.com/products/a", Status = "candidate", Notes = Listings.SearchNote + "." };
        var second = new Evidence { OwnerId = Adam, GarmentId = g.Id, Kind = "url", Url = "https://www.onequince.com/products/b", Status = "candidate", Notes = Listings.SearchNote + "." };
        db.Evidence.AddRange(first, second);
        db.Jobs.Add(new Job { OwnerId = Adam, Kind = "listing", GarmentId = g.Id, RequestId = "running", Status = JobStatus.Running, StartedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync(Ct);

        await garments.SelectMatchAsync(g.Id, second.Id);
        // A second pick while that one still waits is covered by it: it reads the latest pick when it starts.
        await garments.SelectMatchAsync(g.Id, first.Id);

        Assert.Equal(1, await db.Jobs.CountAsync(j => j.Kind == "listing" && j.Status == JobStatus.Queued, Ct));
    }

    [Fact]
    public void An_order_photo_doesnt_settle_which_of_several_open_links_is_theirs()
    {
        var g = Wardrobe.Piece("Tee", "t-shirt", owner: Adam);
        var evidence = new List<Evidence>
        {
            new() { GarmentId = g.Id, Kind = "note", Status = "confirmed", ImageUrl = "https://cdn.onequince.com/tee.jpg" },
            new() { GarmentId = g.Id, Kind = "url", Status = "candidate", Url = "https://www.onequince.com/products/tee-a", Notes = "Link you gave." },
            new() { GarmentId = g.Id, Kind = "url", Status = "candidate", Url = "https://www.onequince.com/products/tee-b", Notes = "Link you gave." },
        };

        var source = Listings.PickSource(g, evidence);

        Assert.True(source.AwaitingChoice);
        Assert.Equal("https://cdn.onequince.com/tee.jpg", source.ImageUrl);
    }

    [Fact]
    public async Task Retry_reruns_the_photo_job_and_never_a_shop_or_web_search()
    {
        using var store = new TestDb();
        var (garments, _, db) = Service(store, Adam);
        await using var _ = db;
        var g = await AddAsync(db, Wardrobe.Piece("Tee", "t-shirt", owner: Adam));
        var intake = new Job { OwnerId = Adam, Kind = "intake", GarmentId = g.Id, RequestId = "photo", Status = JobStatus.Failed, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-10) };
        var web = new Job { OwnerId = Adam, Kind = "listing-web", GarmentId = g.Id, RequestId = "web", Status = JobStatus.Failed, CreatedAt = DateTimeOffset.UtcNow };
        db.Jobs.AddRange(intake, web);
        await db.SaveChangesAsync(Ct);

        var retried = await garments.RetryAsync(g.Id);

        Assert.Equal(intake.Id, retried.Id);
        Assert.Equal(JobStatus.Failed, (await db.Jobs.SingleAsync(j => j.Id == web.Id, Ct)).Status);

        var other = await AddAsync(db, Wardrobe.Piece("Shirt", "shirt", owner: Adam));
        db.Jobs.Add(new Job { OwnerId = Adam, Kind = "listing", GarmentId = other.Id, RequestId = "shop", Status = JobStatus.Failed });
        await db.SaveChangesAsync(Ct);
        var error = await Assert.ThrowsAsync<ServiceException>(() => garments.RetryAsync(other.Id));
        Assert.Equal("Nothing is waiting to retry.", error.Message);
    }
}
