using System.IO.Compression;
using System.Text.Json;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class RecentlyDeletedTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Mum = Guid.NewGuid();
    private static readonly MediaStore Media = new(new BlobServiceClient("UseDevelopmentStorage=true"));

    private static GarmentService Garments(CloakroomDb db, Guid me, FakeQueues? queues = null) => new(db, new CurrentAccount { Id = me }, Media,
        new JobQueue(queues ?? new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()),
        Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);

    private static RecentlyDeletedService Deleted(CloakroomDb db, Guid me, FakeQueues? queues = null) =>
        new(db, Garments(db, me, queues), Media, Links.None, NullLogger<RecentlyDeletedService>.Instance);

    private static JsonElement Json(object value) => JsonSerializer.SerializeToElement(value, JsonSerializerOptions.Web);

    // A garment with a photo, a label revision and evidence, so restore and purge can be checked against all of them.
    private static async Task<(Garment Garment, MediaAsset Photo)> SeedAsync(CloakroomDb db, Guid owner, string name = "Navy chinos")
    {
        var g = Wardrobe.Piece(name, "pants", "navy", owner: owner);
        var photo = new MediaAsset { OwnerId = owner, GarmentId = g.Id, Kind = "original", BlobName = $"{owner}/{g.Id}.jpg", ContentType = "image/jpeg", Size = 100 };
        g.DisplayAssetId = photo.Id;
        db.Garments.Add(g);
        db.Media.Add(photo);
        db.Revisions.Add(new PhotoRevision { OwnerId = owner, GarmentId = g.Id, Number = 1 });
        db.Evidence.Add(new Evidence { OwnerId = owner, GarmentId = g.Id, Kind = "receipt", Notes = "Bought in March" });
        await db.SaveChangesAsync();
        return (g, photo);
    }

    [Fact]
    public async Task A_deleted_garment_leaves_every_list_but_keeps_its_photos_labels_and_evidence()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var (g, photo) = await SeedAsync(db, Adam);
        var (kept, _) = await SeedAsync(db, Adam, "White shirt");
        db.Outfits.Add(new Outfit { OwnerId = Adam, Name = "Weekend", Items = [new OutfitSlot { GarmentId = g.Id, Slot = "bottom" }, new OutfitSlot { GarmentId = kept.Id, Slot = "top" }] });
        await db.SaveChangesAsync();
        var garments = Garments(db, Adam);

        await garments.DeleteAsync(g.Id);
        db.ChangeTracker.Clear();

        var list = Json(await garments.ListAsync(null, null, null, null, null));
        var search = Json(await garments.ListAsync(null, null, "chinos", null, null));
        Assert.DoesNotContain(g.Id.ToString(), list.GetRawText());
        Assert.Contains(kept.Id.ToString(), list.GetRawText());
        Assert.DoesNotContain(g.Id.ToString(), search.GetRawText());
        Assert.Equal(404, (await Assert.ThrowsAsync<ServiceException>(() => garments.FindAsync(g.Id))).Status);
        Assert.False(await GarmentService.VisibleMedia(db).AnyAsync(m => m.Id == photo.Id));
        Assert.DoesNotContain(g.Id.ToString(), Json(await new SizingService(db, Links.None).ListAsync()).GetRawText());
        Assert.Equal(new[] { g.Id, kept.Id }.Order(), (await db.Outfits.SingleAsync()).Items.Select(i => i.GarmentId).Order());

        // Nothing was removed, so a restore brings it all back.
        Assert.Equal(1, await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).CountAsync(m => m.GarmentId == g.Id));
        Assert.Equal(1, await db.Revisions.CountAsync(r => r.GarmentId == g.Id));
        Assert.Equal(1, await db.Evidence.CountAsync(e => e.GarmentId == g.Id));

        var stored = await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).SingleAsync(x => x.Id == g.Id);
        Assert.NotNull(stored.DeletedAt);
        Assert.Equal(Adam, stored.DeletedById);
    }

    [Fact]
    public async Task The_export_leaves_out_deleted_garments_and_their_photos_revisions_and_evidence()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        db.Accounts.Add(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" });
        var (g, _) = await SeedAsync(db, Adam);
        g.DeletedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await using var output = new MemoryStream();
        await Garments(db, Adam).WriteExportAsync(output, TestContext.Current.CancellationToken);
        output.Position = 0;
        using var zip = new ZipArchive(output, ZipArchiveMode.Read);
        await using var manifest = zip.GetEntry("cloakroom.json")!.Open();
        var data = await JsonDocument.ParseAsync(manifest, cancellationToken: TestContext.Current.CancellationToken);

        foreach (var set in new[] { "garments", "media", "revisions", "evidence" })
            Assert.Equal(0, data.RootElement.GetProperty(set).GetArrayLength());
    }

    [Fact]
    public async Task A_shared_outfit_never_shows_a_deleted_piece()
    {
        using var store = new TestDb();
        var outfit = Guid.NewGuid();
        Garment g;
        using (var db = store.Open(Adam))
        {
            db.Accounts.AddRange(new Account { Id = Adam, Email = "adam@example.com", DisplayName = "Adam" }, new Account { Id = Mum, Email = "mum@example.com", DisplayName = "Mum" });
            (g, _) = await SeedAsync(db, Adam);
            g.DeletedAt = DateTimeOffset.UtcNow;
            db.Outfits.Add(new Outfit { Id = outfit, OwnerId = Adam, Name = "Weekend", Items = [new OutfitSlot { GarmentId = g.Id, Slot = "bottom" }] });
            db.Shares.Add(new Share { OwnerId = Adam, GranteeId = Mum, ResourceType = "outfit", ResourceId = outfit });
            await db.SaveChangesAsync();
        }
        using (var db = store.Open(Mum))
        {
            var shares = new ShareService(db, new CurrentAccount { Id = Mum }, Links.None);
            Assert.DoesNotContain("Navy chinos", Json(await shares.SharedOutfitAsync(outfit)).GetRawText());
            Assert.Null(await shares.SharedMediaAsync(g.DisplayAssetId!.Value));
        }
    }

    [Fact]
    public async Task The_list_marks_deleted_drafts_so_restoring_says_they_go_back_to_review()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var (draft, _) = await SeedAsync(db, Adam, "New shorts");
        var (saved, _) = await SeedAsync(db, Adam, "Old chinos");
        draft.Status = GarmentStatus.Draft;
        saved.Status = GarmentStatus.Active;
        await db.SaveChangesAsync();
        await Garments(db, Adam).DeleteAsync(draft.Id);
        await Garments(db, Adam).DeleteAsync(saved.Id);

        var items = Json(await Deleted(db, Adam).ListAsync()).GetProperty("items").EnumerateArray().ToList();
        Assert.True(items.Single(i => i.GetProperty("id").GetGuid() == draft.Id).GetProperty("draft").GetBoolean());
        Assert.False(items.Single(i => i.GetProperty("id").GetGuid() == saved.Id).GetProperty("draft").GetBoolean());
    }

    [Fact]
    public async Task Restore_brings_the_garment_back_and_restarts_the_processing_the_delete_stopped()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var (g, photo) = await SeedAsync(db, Adam);
        db.Jobs.Add(new Job { OwnerId = Adam, GarmentId = g.Id, Kind = "intake", RequestId = "r", Status = JobStatus.Running, StartedAt = DateTimeOffset.UtcNow });
        await db.SaveChangesAsync();
        var queues = new FakeQueues();
        await Garments(db, Adam).DeleteAsync(g.Id);
        Assert.Equal(GarmentService.DeletedJobError, (await db.Jobs.SingleAsync()).Error);

        var listed = Json(await Deleted(db, Adam).ListAsync()).GetProperty("items");
        Assert.Equal(g.Id, listed[0].GetProperty("id").GetGuid());
        Assert.Equal("garment", listed[0].GetProperty("type").GetString());
        Assert.Equal(30, listed[0].GetProperty("daysLeft").GetInt32());
        Assert.NotNull(await Deleted(db, Adam).ThumbnailAsync(photo.Id));

        await Deleted(db, Adam, queues).RestoreAsync("garment", g.Id);
        db.ChangeTracker.Clear();

        var back = await Garments(db, Adam).FindAsync(g.Id);
        Assert.Null(back.DeletedAt);
        Assert.Equal(photo.Id, back.DisplayAssetId);
        Assert.True(await GarmentService.VisibleMedia(db).AnyAsync(m => m.Id == photo.Id));
        Assert.Equal(JobStatus.Queued, (await db.Jobs.SingleAsync()).Status);
        Assert.Single(queues.Queue.Sent);
        Assert.Empty(Json(await Deleted(db, Adam).ListAsync()).GetProperty("items").EnumerateArray());
        Assert.Null(await Deleted(db, Adam).ThumbnailAsync(photo.Id));
        // Restoring twice is harmless.
        await Deleted(db, Adam).RestoreAsync("garment", g.Id);
    }

    [Fact]
    public async Task Looks_trips_and_wear_history_skip_a_deleted_piece_and_get_it_back_on_restore()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var (g, _) = await SeedAsync(db, Adam);
        var (shirt, _) = await SeedAsync(db, Adam, "White shirt");
        var (tee, _) = await SeedAsync(db, Adam, "Gray tee");
        var outfit = new Outfit { OwnerId = Adam, Name = "Weekend", Items = [new OutfitSlot { GarmentId = shirt.Id, Slot = "top", Order = 0 }, new OutfitSlot { GarmentId = g.Id, Slot = "bottom", Order = 1, Locked = true }] };
        var trip = new Trip { OwnerId = Adam, Name = "Chicago", Entries = [new TripEntry { Kind = "garment", Label = g.Name, GarmentId = g.Id, Pinned = true }, new TripEntry { Kind = "checklist", Label = "Umbrella" }] };
        var wear = new WearEvent { OwnerId = Adam, OutfitId = outfit.Id, OutfitName = "Weekend", Date = DateOnly.FromDateTime(DateTime.UtcNow), Items = [new WornItem { GarmentId = g.Id, Name = g.Name, Slot = "bottom" }] };
        db.AddRange(outfit, trip, wear);
        await db.SaveChangesAsync();
        var me = new CurrentAccount { Id = Adam };
        var outfits = new OutfitService(db, me, Links.None, null!);
        var trips = new TripService(db, me, outfits, null!, Links.None);

        await Garments(db, Adam).DeleteAsync(g.Id);
        db.ChangeTracker.Clear();

        var look = Json(await outfits.GetAsync(outfit.Id)).GetProperty("outfit");
        Assert.Equal([shirt.Id], look.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("garmentId").GetGuid()));
        Assert.Equal(1, look.GetProperty("deletedPieces").GetInt32());
        var plan = Json(await trips.GetAsync(trip.Id));
        Assert.Equal(["Umbrella"], plan.GetProperty("entries").EnumerateArray().Select(e => e.GetProperty("label").GetString()));
        Assert.Equal(1, plan.GetProperty("total").GetInt32());
        Assert.Equal(1, Json(await trips.ListAsync())[0].GetProperty("total").GetInt32());
        var worn = Json(await outfits.HistoryAsync(null, null))[0].GetProperty("items")[0];
        Assert.True(worn.GetProperty("removed").GetBoolean());
        Assert.Equal("Navy chinos", worn.GetProperty("name").GetString());

        // Editing the look while the piece is deleted keeps its place for a restore. Filling its slot would replace it.
        await outfits.SwapAsync(outfit.Id, "top", tee.Id, null);
        db.ChangeTracker.Clear();

        await Deleted(db, Adam).RestoreAsync("garment", g.Id);
        db.ChangeTracker.Clear();

        look = Json(await outfits.GetAsync(outfit.Id)).GetProperty("outfit");
        Assert.Equal([tee.Id, g.Id], look.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("garmentId").GetGuid()));
        Assert.True(look.GetProperty("items")[1].GetProperty("locked").GetBoolean());
        Assert.Equal(0, look.GetProperty("deletedPieces").GetInt32());
        plan = Json(await trips.GetAsync(trip.Id));
        Assert.Contains(plan.GetProperty("entries").EnumerateArray(), e => e.TryGetProperty("garmentId", out var id) && id.ValueKind == JsonValueKind.String && id.GetGuid() == g.Id && e.GetProperty("pinned").GetBoolean());
        Assert.False(Json(await outfits.HistoryAsync(null, null))[0].GetProperty("items")[0].GetProperty("removed").GetBoolean());
    }

    [Fact]
    public async Task A_deleted_portrait_hides_with_its_previews_and_restores_with_them()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var portrait = new MediaAsset { OwnerId = Adam, Kind = "portrait", BlobName = "p.jpg", ContentType = "image/jpeg", Size = 50 };
        db.Media.Add(portrait);
        db.Visualizations.Add(new Visualization { OwnerId = Adam, PortraitAssetId = portrait.Id, Mode = "board", RequestId = "v" });
        await db.SaveChangesAsync();
        var config = new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build();
        VisualizerService Visualizer() => new(db, new CurrentAccount { Id = Adam }, Garments(db, Adam), Media, Links.None, config,
            Options.Create(new CloakroomOptions()), new JobQueue(new FakeQueues()), NullLogger<VisualizerService>.Instance);

        await Visualizer().DeletePortraitAsync(portrait.Id);
        db.ChangeTracker.Clear();

        Assert.False(await db.Media.AnyAsync(m => m.Kind == "portrait"));
        Assert.Empty(Json(await Visualizer().ListAsync()).GetProperty("items").EnumerateArray());
        Assert.Equal("portrait", Json(await Deleted(db, Adam).ListAsync()).GetProperty("items")[0].GetProperty("type").GetString());

        await Deleted(db, Adam).RestoreAsync("portrait", portrait.Id);
        db.ChangeTracker.Clear();

        Assert.True(await db.Media.AnyAsync(m => m.Id == portrait.Id));
        Assert.Single(Json(await Visualizer().ListAsync()).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Someone_else_cant_see_restore_or_delete_your_deleted_pieces()
    {
        using var store = new TestDb();
        Garment g;
        using (var db = store.Open(Adam))
        {
            (g, _) = await SeedAsync(db, Adam);
            await Garments(db, Adam).DeleteAsync(g.Id);
        }
        using (var db = store.Open(Mum))
        {
            var deleted = Deleted(db, Mum);
            Assert.Empty(Json(await deleted.ListAsync()).GetProperty("items").EnumerateArray());
            Assert.Equal(404, (await Assert.ThrowsAsync<ServiceException>(() => deleted.RestoreAsync("garment", g.Id))).Status);
            Assert.Equal(404, (await Assert.ThrowsAsync<ServiceException>(() => deleted.DeleteNowAsync("garment", g.Id))).Status);
            Assert.Null(await deleted.ThumbnailAsync(g.DisplayAssetId!.Value));
        }
        using (var db = store.Open(Adam))
            Assert.True(await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AnyAsync(x => x.Id == g.Id && x.DeletedAt != null));
    }

    [Fact]
    public async Task Delete_now_only_works_on_something_already_in_recently_deleted()
    {
        using var store = new TestDb();
        using var db = store.Open(Adam);
        var (g, _) = await SeedAsync(db, Adam);

        Assert.Equal(404, (await Assert.ThrowsAsync<ServiceException>(() => Deleted(db, Adam).DeleteNowAsync("garment", g.Id))).Status);
        Assert.True(await db.Garments.AnyAsync(x => x.Id == g.Id));
    }

    [Fact]
    public async Task The_purge_removes_everything_deleted_over_30_days_ago_for_every_account_and_keeps_the_rest()
    {
        using var store = new TestDb();
        var now = DateTimeOffset.UtcNow;
        Garment old, recent, mums;
        MediaAsset oldPortrait;
        using (var db = store.Open(Adam))
        {
            (old, _) = await SeedAsync(db, Adam, "Old sweater");
            (recent, _) = await SeedAsync(db, Adam, "Recent sweater");
            db.AddRange(
                new Outfit { OwnerId = Adam, Name = "Cosy", Items = [new OutfitSlot { GarmentId = old.Id, Slot = "top" }, new OutfitSlot { GarmentId = recent.Id, Slot = "top" }] },
                new Trip { OwnerId = Adam, Name = "Lakes", Entries = [new TripEntry { Kind = "garment", Label = old.Name, GarmentId = old.Id }] },
                new WearEvent { OwnerId = Adam, OutfitName = "Cosy", Date = DateOnly.FromDateTime(DateTime.UtcNow), Items = [new WornItem { GarmentId = old.Id, Name = old.Name, Slot = "top" }] });
            old.DeletedAt = now.AddDays(-31);
            recent.DeletedAt = now.AddDays(-29);
            oldPortrait = new MediaAsset { OwnerId = Adam, Kind = "portrait", BlobName = "portrait.jpg", ContentType = "image/jpeg", DeletedAt = now.AddDays(-40) };
            db.Media.Add(oldPortrait);
            await db.SaveChangesAsync();
        }
        using (var db = store.Open(Mum))
        {
            (mums, _) = await SeedAsync(db, Mum, "Mum's coat");
            mums.DeletedAt = now.AddDays(-45);
            await db.SaveChangesAsync();
        }

        List<string> blobs;
        using (var db = store.Open(Guid.Empty))
            blobs = await RecentlyDeletedService.PurgeExpiredAsync(db, Media, now.AddDays(-RecentlyDeletedService.RetentionDays));

        Assert.Equal(new[] { $"{Adam}/{old.Id}.jpg", "portrait.jpg", $"{Mum}/{mums.Id}.jpg" }.Order(), blobs.Order());
        using (var db = store.Open(Adam))
        {
            var left = await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).Select(x => x.Id).ToListAsync();
            Assert.Equal([recent.Id], left);
            Assert.False(await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).AnyAsync(m => m.GarmentId == old.Id || m.Id == oldPortrait.Id));
            Assert.False(await db.Revisions.AnyAsync(r => r.GarmentId == old.Id));
            Assert.False(await db.Evidence.AnyAsync(e => e.GarmentId == old.Id));
            Assert.True(await db.Evidence.AnyAsync(e => e.GarmentId == recent.Id));
            // Purging is what takes a piece out of looks, trips and wear history, as a delete used to.
            Assert.Equal([recent.Id], (await db.Outfits.SingleAsync()).Items.Select(i => i.GarmentId));
            var line = (await db.Trips.SingleAsync()).Entries.Single();
            Assert.Null(line.GarmentId);
            Assert.Equal("Old sweater (removed from wardrobe)", line.Label);
            var worn = (await db.WearEvents.SingleAsync()).Items.Single();
            Assert.Null(worn.GarmentId);
            Assert.Equal("Old sweater", worn.Name);
        }
        using (var db = store.Open(Mum))
            Assert.False(await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AnyAsync());
    }

    [Fact]
    public async Task The_purge_runs_at_most_once_a_day()
    {
        using var store = new TestDb();
        var now = DateTimeOffset.UtcNow;
        using (var db = store.Open(Adam))
        {
            var (g, _) = await SeedAsync(db, Adam);
            g.DeletedAt = now.AddDays(-31);
            await db.SaveChangesAsync();
        }

        using (var db = store.Open(Guid.Empty))
            Assert.Equal(now.AddDays(1), await RecentlyDeletedPurge.RunIfDueAsync(db, Media, now, NullLogger.Instance));
        using (var db = store.Open(Adam))
        {
            Assert.False(await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AnyAsync());
            var (again, _) = await SeedAsync(db, Adam, "Second");
            again.DeletedAt = now.AddDays(-31);
            await db.SaveChangesAsync();
        }

        // Later the same day nothing runs, and the answer says when it next will.
        using (var db = store.Open(Guid.Empty))
            Assert.Equal(now.AddDays(1), await RecentlyDeletedPurge.RunIfDueAsync(db, Media, now.AddHours(6), NullLogger.Instance));
        using (var db = store.Open(Adam))
            Assert.True(await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AnyAsync());

        using (var db = store.Open(Guid.Empty))
            await RecentlyDeletedPurge.RunIfDueAsync(db, Media, now.AddDays(1).AddMinutes(1), NullLogger.Instance);
        using (var db = store.Open(Adam))
            Assert.False(await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AnyAsync());
    }
}
