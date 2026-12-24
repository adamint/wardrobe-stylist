using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class FullReviewFixTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static (GarmentService Garments, CloakroomDb Db) Service(TestDb store, Guid owner, CloakroomOptions? options = null)
    {
        var db = store.Open(owner);
        var garments = new GarmentService(db, new CurrentAccount { Id = owner }, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")),
            new JobQueue(new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(options ?? new CloakroomOptions()),
            Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);
        return (garments, db);
    }

    [Fact]
    public async Task A_detail_photo_becomes_the_main_photo_and_the_generated_one_is_only_checked()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store, Adam);
        await using var _ = db;
        var g = Wardrobe.Piece("Navy tee", "t-shirt", owner: Adam);
        var generated = new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "original", View = "front", BlobName = "a/gen", ContentType = "image/png" };
        var real = new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "view", View = "detail", BlobName = "a/real", ContentType = "image/jpeg" };
        var oldThumb = new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "thumbnail", View = "original", BlobName = "a/t", ContentType = "image/jpeg" };
        g.OriginalAssetId = generated.Id;
        db.Garments.Add(g);
        db.Media.AddRange(generated, real, oldThumb);
        await db.SaveChangesAsync(Ct);

        var (_, changed) = await garments.PromoteViewAsync(g.Id, null, previousIsGenerated: true, Ct);

        Assert.True(changed);
        Assert.Equal(real.Id, g.OriginalAssetId);
        Assert.Equal("original", real.Kind);
        Assert.Equal(CatalogSubmission.AssetKind, generated.Kind);
        Assert.Equal(GarmentService.PromotedThumbnail, oldThumb.View);
        var check = Assert.Single(db.Revisions.Where(r => r.GarmentId == g.Id).ToList());
        Assert.True(CatalogSubmission.Is(check.Instruction));
        Assert.Equal(generated.Id, check.SourceAssetId);
        var job = Assert.Single(db.Jobs.Where(j => j.GarmentId == g.Id && j.Kind == "promote").ToList());
        Assert.Equal(job.Id, check.JobId);

        // ChatGPT retrying the fix doesn't promote anything else.
        var (_, again) = await garments.PromoteViewAsync(g.Id, null, previousIsGenerated: true, Ct);
        Assert.False(again);
        Assert.Equal(real.Id, g.OriginalAssetId);
    }

    [Fact]
    public async Task Older_pieces_still_match_an_occasion_filter_in_a_large_wardrobe()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store, Adam);
        await using var _ = db;
        var start = DateTimeOffset.UtcNow.AddDays(-10);
        var oldest = Wardrobe.Piece("Interview blazer", "blazer", owner: Adam);
        oldest.Occasions = ["work"];
        oldest.UpdatedAt = start;
        db.Garments.Add(oldest);
        for (var i = 1; i <= 520; i++)
        {
            var g = Wardrobe.Piece($"Tee {i}", "t-shirt", owner: Adam);
            g.UpdatedAt = start.AddMinutes(i);
            db.Garments.Add(g);
        }
        await db.SaveChangesAsync(Ct);

        var work = Assert.IsAssignableFrom<System.Collections.IList>(await garments.ListAsync(null, null, null, null, "work"));
        var all = Assert.IsAssignableFrom<System.Collections.IList>(await garments.ListAsync(null, null, null, null, null));

        Assert.Single(work);
        Assert.Equal(521, all.Count);
    }

    [Fact]
    public async Task An_old_photo_failure_that_a_later_job_got_past_isnt_shown()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store, Adam);
        await using var _ = db;
        var g = Wardrobe.Piece("Ponto shorts", "shorts", owner: Adam);
        db.Garments.Add(g);
        var start = DateTimeOffset.UtcNow.AddHours(-1);
        db.Jobs.AddRange(
            new Job { OwnerId = Adam, GarmentId = g.Id, RequestId = "a", Kind = "revise", Status = JobStatus.Failed, Error = "No", CreatedAt = start },
            new Job { OwnerId = Adam, GarmentId = g.Id, RequestId = "b", Kind = "revise", Status = JobStatus.Succeeded, CreatedAt = start.AddMinutes(5) });
        await db.SaveChangesAsync(Ct);

        var item = System.Text.Json.JsonSerializer.SerializeToElement(await garments.ListAsync(null, null, null, null, null))[0];

        Assert.Equal(System.Text.Json.JsonValueKind.Null, item.GetProperty("processing").ValueKind);
    }

    [Fact]
    public async Task The_review_queue_shows_the_newest_draft_not_the_photo_it_replaces()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store, Adam);
        await using var _ = db;
        var g = Wardrobe.Piece("Oatmeal shorts", "shorts", owner: Adam);
        var shown = new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "thumbnail", BlobName = "a/shown", ContentType = "image/jpeg" };
        g.ThumbnailAssetId = shown.Id;
        db.Garments.Add(g);
        db.Media.Add(shown);
        foreach (var (number, status) in new[] { (1, RevisionStatus.Approved), (2, RevisionStatus.Superseded), (3, RevisionStatus.Ready), (4, RevisionStatus.Failed) })
        {
            var draft = new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "draft", BlobName = $"a/d{number}", ContentType = "image/jpeg" };
            var revision = new PhotoRevision { OwnerId = Adam, GarmentId = g.Id, Number = number, Instruction = "x", Status = status, AssetId = draft.Id };
            db.Media.AddRange(draft, new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "thumbnail", BlobName = $"a/t{number}", ContentType = "image/jpeg", View = revision.Id.ToString() });
            db.Revisions.Add(revision);
        }
        await db.SaveChangesAsync(Ct);
        var readyThumb = await db.Media.Where(m => m.BlobName == "a/t3").Select(m => m.Id).SingleAsync(Ct);

        var photos = System.Text.Json.JsonSerializer.SerializeToElement(await garments.ListAsync("photos", null, null, null, null))[0];
        var wardrobe = System.Text.Json.JsonSerializer.SerializeToElement(await garments.ListAsync(null, null, null, null, null))[0];

        Assert.Equal($"/media/{readyThumb}", photos.GetProperty("draftThumbnail").GetString());
        Assert.Equal($"/media/{shown.Id}", photos.GetProperty("thumbnail").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, wardrobe.GetProperty("draftThumbnail").ValueKind);
    }

    [Fact]
    public async Task A_revision_discarded_while_it_renders_isnt_published()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store, Adam);
        await using var _ = db;
        var g = Wardrobe.Piece("Linen shirt", "shirt", owner: Adam);
        var revision = new PhotoRevision { OwnerId = Adam, GarmentId = g.Id, Number = 1 };
        db.Garments.Add(g);
        db.Revisions.Add(revision);
        await db.SaveChangesAsync(Ct);

        // The worker loaded the pending revision before the person discarded it.
        await using var worker = store.Open(Adam);
        var rendering = await worker.Revisions.SingleAsync(r => r.Id == revision.Id, Ct);
        await garments.DecideRevisionAsync(g.Id, revision.Id, "discard");

        rendering.Status = RevisionStatus.Ready;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => worker.SaveChangesAsync(Ct));
        await using var check = store.Open(Adam);
        Assert.Equal(RevisionStatus.Discarded, (await check.Revisions.SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task Two_sign_ups_cant_both_claim_one_invite()
    {
        using var store = new TestDb();
        var invite = new Invite { CodeHash = "hash", Email = "sam@example.com" };
        await using (var setup = store.Open(Guid.Empty))
        {
            setup.Invites.Add(invite);
            await setup.SaveChangesAsync(Ct);
        }

        await using var first = store.Open(Guid.Empty);
        await using var second = store.Open(Guid.Empty);
        var a = await first.Invites.SingleAsync(Ct);
        var b = await second.Invites.SingleAsync(Ct);
        a.AcceptedAt = DateTimeOffset.UtcNow;
        b.AcceptedAt = DateTimeOffset.UtcNow;
        await first.SaveChangesAsync(Ct);

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => second.SaveChangesAsync(Ct));
    }

    [Fact]
    public async Task Storage_room_counts_photos_this_request_added_but_hasnt_saved()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store, Adam, new CloakroomOptions { StorageQuotaBytes = 1000 });
        await using var _ = db;
        db.Media.Add(new MediaAsset { OwnerId = Adam, Kind = "original", BlobName = "a", ContentType = "image/jpeg", Size = 600 });
        await db.SaveChangesAsync(Ct);
        db.Media.Add(new MediaAsset { OwnerId = Adam, Kind = "view", BlobName = "b", ContentType = "image/jpeg", Size = 300 });

        Assert.Equal(100, await garments.RoomLeftAsync(Ct));
        // Someone else's photos don't use up this person's room.
        await using var other = store.Open(Other);
        other.Media.Add(new MediaAsset { OwnerId = Other, Kind = "original", BlobName = "c", ContentType = "image/jpeg", Size = 900 });
        await other.SaveChangesAsync(Ct);
        Assert.Equal(100, await garments.RoomLeftAsync(Ct));
    }

    [Fact]
    public void Ids_inside_saved_cards_follow_the_import()
    {
        var garment = Guid.NewGuid();
        var photo = Guid.NewGuid();
        var unrelated = Guid.NewGuid();
        var ids = new Dictionary<Guid, Guid> { [garment] = Guid.NewGuid(), [photo] = Guid.NewGuid() };
        var cards = $$"""[{"garmentId":"{{garment}}","image":"/api/media/{{photo:N}}","upper":"{{garment.ToString().ToUpperInvariant()}}","other":"{{unrelated}}"}]""";

        var remapped = GarmentService.RemapIds(cards, ids)!;

        Assert.Contains(ids[garment].ToString(), remapped);
        Assert.Contains($"/api/media/{ids[photo]:N}", remapped);
        Assert.Contains(ids[garment].ToString().ToUpperInvariant(), remapped);
        Assert.Contains(unrelated.ToString(), remapped);
        Assert.DoesNotContain(garment.ToString(), remapped, StringComparison.OrdinalIgnoreCase);
        Assert.Null(GarmentService.RemapIds(null, ids));
    }

    [Fact]
    public async Task Imported_conversations_point_their_cards_at_the_imported_garments()
    {
        using var store = new TestDb();
        var (adamGarments, adamDb) = Service(store, Adam);
        Guid oldId;
        await using (adamDb)
        {
            adamDb.Accounts.AddRange(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" },
                new Account { Id = Other, Email = "sam@example.com", DisplayName = "Sam" });
            var g = Wardrobe.Piece("Navy chinos", "chinos", owner: Adam);
            adamDb.Garments.Add(g);
            oldId = g.Id;
            adamDb.Conversations.Add(new Conversation
            {
                OwnerId = Adam, ContextGarmentIds = [g.Id, Guid.NewGuid()],
                Messages = [new ChatMessage { Role = "assistant", Text = "Try these.", Cards = $$"""[{"type":"garment","id":"{{g.Id}}"}]""" }],
            });
            await adamDb.SaveChangesAsync(Ct);
        }
        using var zip = new MemoryStream();
        var (exporter, exportDb) = Service(store, Adam);
        await using (exportDb) await exporter.WriteExportAsync(zip, Ct);
        zip.Position = 0;

        var (importer, db) = Service(store, Other);
        await using var _ = db;
        await importer.ImportAsync(zip, Ct);

        var garment = await db.Garments.SingleAsync(Ct);
        var conversation = await db.Conversations.SingleAsync(Ct);
        Assert.Equal([garment.Id], conversation.ContextGarmentIds);
        Assert.Contains(garment.Id.ToString(), conversation.Messages.Single().Cards);
        Assert.DoesNotContain(oldId.ToString(), conversation.Messages.Single().Cards);
    }

    [Fact]
    public void Names_and_emails_longer_than_their_columns_get_a_clear_answer()
    {
        Assert.Null(AccountFields.Check("sam@example.com", new string('a', 100)));
        Assert.Contains("100 characters", AccountFields.Check("sam@example.com", new string('a', 101)));
        Assert.Contains("256 characters", AccountFields.Check(new string('a', 250) + "@example.com", "Sam"));
        // The name an account falls back to (from the invite or the email) is clipped rather than rejected.
        Assert.Equal(100, AccountFields.Clip(new string('a', 140)).Length);
    }

    [Fact]
    public async Task A_possible_duplicate_card_shows_the_other_pieces_small_thumbnail_rather_than_its_full_photo()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store, Adam);
        await using var _ = db;
        var existing = Wardrobe.Piece("Oatmeal sweat shorts", "shorts", owner: Adam);
        existing.DisplayAssetId = Guid.NewGuid();
        existing.ThumbnailAssetId = Guid.NewGuid();
        var draft = Wardrobe.Piece("New shorts", "shorts", owner: Adam);
        draft.Status = GarmentStatus.Draft;
        draft.PossibleDuplicateOfId = existing.Id;
        db.Garments.AddRange(existing, draft);
        await db.SaveChangesAsync(Ct);

        var shown = System.Text.Json.JsonSerializer.SerializeToElement(await garments.DetailAsync(draft.Id), System.Text.Json.JsonSerializerOptions.Web);
        var image = shown.GetProperty("duplicateOf").GetProperty("image").GetString();
        Assert.Equal($"/media/{existing.ThumbnailAssetId}", image);
    }
}
