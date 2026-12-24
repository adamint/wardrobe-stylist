using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Tests;

public class AutoApplyTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Garment Piece(string name = "Kore short", string category = "shorts")
    {
        var g = Wardrobe.Piece(name, category, owner: Adam);
        g.Status = GarmentStatus.Draft;
        return g;
    }

    [Fact]
    public void Found_labels_fill_in_but_never_replace_what_the_person_set()
    {
        var g = Piece();
        g.Color = "taupe";
        g.ConfirmedFields.Add("color");

        Assert.True(AutoLabels.Apply(g, "brand", "Vuori", "photo"));
        Assert.False(AutoLabels.Apply(g, "color", "brown", "listing"));

        Assert.Equal("Vuori", g.Brand);
        Assert.Equal("taupe", g.Color);
        // The finding for the confirmed field is kept for the person to look at, and nothing else is.
        Assert.Equal("color", Assert.Single(g.Suggestions).Field);
        Assert.Equal("brand", Assert.Single(g.AutoFilled).Field);
    }

    [Fact]
    public void A_listing_beats_the_AI_but_the_AI_doesnt_replace_a_listing()
    {
        var g = Piece();
        AutoLabels.Apply(g, "fabric", "cotton", "photo");
        Assert.True(AutoLabels.Apply(g, "fabric", "polyester, elastane", "listing"));
        Assert.False(AutoLabels.Apply(g, "fabric", "cotton", "photo"));
        Assert.Equal("polyester, elastane", g.Fabric);
        // Undo goes back to what was there before anything filled it in.
        Assert.Null(Assert.Single(g.AutoFilled).Previous);
    }

    [Fact]
    public void Undo_puts_the_old_value_back_and_keeps_it()
    {
        var g = Piece();
        g.Color = "oatmeal";
        AutoLabels.Apply(g, "color", "beige", "photo");
        AutoLabels.Apply(g, "brand", "Vuori", "photo");

        Assert.Equal(["color"], AutoLabels.Undo(g, ["color"]));
        Assert.Equal("oatmeal", g.Color);
        Assert.Contains("color", g.ConfirmedFields);
        Assert.False(AutoLabels.Apply(g, "color", "beige", "photo"));
        Assert.Equal("oatmeal", g.Color);
        Assert.Equal("Vuori", g.Brand);
    }

    [Fact]
    public void Undo_leaves_a_field_the_person_has_changed_since()
    {
        var g = Piece();
        AutoLabels.Apply(g, "color", "beige", "photo");
        g.Color = "taupe";

        Assert.Empty(AutoLabels.Undo(g, null));
        Assert.Equal("taupe", g.Color);
        Assert.Empty(g.AutoFilled);
    }

    [Fact]
    public void Only_a_photo_that_passed_its_checks_applies_itself()
    {
        Assert.True(CatalogMethod.AutoApproves(CatalogMethod.Generated));
        Assert.True(CatalogMethod.AutoApproves(CatalogMethod.Shop));
        Assert.False(CatalogMethod.AutoApproves(CatalogMethod.Cleanup));
        Assert.False(CatalogMethod.AutoApproves(null));
    }

    [Fact]
    public void A_new_piece_waits_in_Review_only_when_it_needs_a_person()
    {
        var g = Piece();
        Assert.True(DraftGate.ShouldSave(g, busy: false, RevisionStatus.Approved));
        Assert.False(DraftGate.ShouldSave(g, busy: true, RevisionStatus.Approved));
        Assert.False(DraftGate.ShouldSave(g, busy: false, RevisionStatus.Failed));

        g.PendingQuestion = Listings.ManyCandidatesQuestion;
        Assert.False(DraftGate.ShouldSave(g, false, null));
        g.PendingQuestion = null;
        g.PossibleDuplicateOfId = Guid.NewGuid();
        Assert.False(DraftGate.ShouldSave(g, false, null));
        g.PossibleDuplicateOfId = null;
        g.ListingStatus = "searching";
        Assert.False(DraftGate.ShouldSave(g, false, null));
    }

    [Fact]
    public async Task The_backfill_applies_passed_photos_and_labels_and_drops_framed_edits()
    {
        using var store = new TestDb();
        await using var db = store.Open(Adam);
        var passed = Piece("Kore short oatmeal");
        passed.Color = "oatmeal";
        passed.ConfirmedFields.Add("color");
        passed.Suggestions.Add(new LabelSuggestion { Field = "color", Value = "beige", Source = "photo", Confidence = 0.7 });
        passed.Suggestions.Add(new LabelSuggestion { Field = "brand", Value = "Vuori", Source = "listing", Confidence = 0.9 });
        var framed = Piece("Kore short taupe");
        framed.Status = GarmentStatus.Active;
        var kept = Piece("Kore short black");
        kept.Status = GarmentStatus.Active;
        kept.UseOriginal = true;
        var old = new PhotoRevision { OwnerId = Adam, GarmentId = passed.Id, Number = 1, Status = RevisionStatus.Approved, AssetId = Guid.NewGuid(), Method = CatalogMethod.Cleanup };
        var draft = new PhotoRevision { OwnerId = Adam, GarmentId = passed.Id, Number = 2, Status = RevisionStatus.Ready, AssetId = Guid.NewGuid(), Method = CatalogMethod.Generated };
        var frame = new PhotoRevision { OwnerId = Adam, GarmentId = framed.Id, Number = 1, Status = RevisionStatus.Approved, AssetId = Guid.NewGuid(),
            Notes = "Rotated right. The garment couldn't be separated from a busy background, so the background was kept." };
        var ignored = new PhotoRevision { OwnerId = Adam, GarmentId = kept.Id, Number = 1, Status = RevisionStatus.Ready, AssetId = Guid.NewGuid(), Method = CatalogMethod.Generated };
        passed.ApprovedRevisionId = old.Id;
        framed.ApprovedRevisionId = frame.Id;
        db.Garments.AddRange(passed, framed, kept);
        db.Revisions.AddRange(old, draft, frame, ignored);
        await db.SaveChangesAsync(Ct);

        var (unframed, approved, labeled) = await CatalogBackfill.FixAsync(db, Ct);

        Assert.Equal((1, 1, 1), (unframed, approved, labeled));
        Assert.Equal(draft.Id, passed.ApprovedRevisionId);
        Assert.Equal(RevisionStatus.Approved, draft.Status);
        // The earlier photo stays in history so going back is one tap.
        Assert.Equal(RevisionStatus.Superseded, old.Status);
        Assert.Equal("Vuori", passed.Brand);
        Assert.Equal("oatmeal", passed.Color);
        Assert.Equal("color", Assert.Single(passed.Suggestions).Field);
        // Nothing needs a person, so the draft goes to the wardrobe.
        Assert.Equal(GarmentStatus.Active, passed.Status);

        Assert.Null(framed.ApprovedRevisionId);
        Assert.True(framed.CatalogNeeded);
        Assert.Equal(RevisionStatus.Superseded, frame.Status);

        Assert.Equal(RevisionStatus.Ready, ignored.Status);
        Assert.Null(kept.ApprovedRevisionId);

        // Running it again changes nothing.
        Assert.Equal((0, 0, 0), await CatalogBackfill.FixAsync(db, Ct));
    }

    [Fact]
    public void The_bulk_bar_counts_finished_failed_and_missing_pieces()
    {
        List<CatalogBatchItem> items =
        [
            new(Guid.NewGuid(), Guid.NewGuid(), CatalogBatch.State(RevisionStatus.Approved, CatalogMethod.Generated), "Done", 100, null),
            new(Guid.NewGuid(), Guid.NewGuid(), CatalogBatch.State(RevisionStatus.Failed, null), null, null, "No luck"),
            new(Guid.NewGuid(), Guid.NewGuid(), CatalogBatch.State(RevisionStatus.Pending, null), "Checking", 55, null),
        ];
        var status = CatalogBatch.Summarize(4, items);
        // A piece deleted mid-batch counts as finished so the bar can still reach the end.
        Assert.Equal((4, 2, 1, 1), (status.Total, status.Done, status.Failed, status.Pending));

        var a = Guid.NewGuid();
        Assert.Equal([a], CatalogBatch.ParseIds($"{a}, nope,,{a}"));
    }

    [Fact]
    public async Task A_shop_photo_in_use_is_cut_out_once_and_a_cutout_already_made_is_shown_again()
    {
        using var store = new TestDb();
        await using var db = store.Open(Adam);
        var g = Piece();
        var shop = new MediaAsset { OwnerId = Adam, GarmentId = g.Id, Kind = "listing", BlobName = "x/listing", ContentType = "image/jpeg" };
        db.Media.Add(shop);
        g.ListingAssetId = shop.Id;
        g.ImageSource = "listing";
        db.Garments.Add(g);
        await db.SaveChangesAsync(Ct);

        var job = Assert.Single(await CatalogBackfill.PlanShopCutoutsAsync(db, 10, Ct));
        await db.SaveChangesAsync(Ct);
        Assert.Equal("revise", job.Kind);
        var revision = await db.Revisions.SingleAsync(r => r.Id == job.RevisionId, Ct);
        Assert.Equal(shop.Id, revision.SourceAssetId);
        // One cutout per shop photo: asking again while it's being made, or at the next start, adds nothing.
        Assert.Null(await ShopCutout.QueueAsync(db, g, Ct));
        Assert.Empty(await CatalogBackfill.PlanShopCutoutsAsync(db, 10, Ct));

        // Once it's applied, picking that shop photo again shows the cutout instead of the raw photo.
        revision.Status = RevisionStatus.Approved;
        g.ApprovedRevisionId = revision.Id;
        g.ImageSource = "listing";
        Assert.Null(await ShopCutout.QueueAsync(db, g, Ct));
        Assert.Equal("photo", g.ImageSource);
    }
}
