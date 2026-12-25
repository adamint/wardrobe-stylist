using System.Net;
using Azure.Storage.Blobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class PhotoFailureTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly DateTimeOffset Start = DateTimeOffset.UtcNow.AddHours(-1);

    private static (GarmentService Garments, CloakroomDb Db) Service(TestDb store)
    {
        var db = store.Open(Adam);
        var garments = new GarmentService(db, new CurrentAccount { Id = Adam }, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")),
            new JobQueue(new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()),
            Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);
        return (garments, db);
    }

    private static Job PhotoJob(Garment g, string kind, JobStatus status, string? error, int minutes) => new()
    {
        OwnerId = Adam, GarmentId = g.Id, RequestId = Guid.NewGuid().ToString(), Kind = kind, Status = status, Error = error, CreatedAt = Start.AddMinutes(minutes),
    };

    [Fact]
    public async Task Couldnt_be_processed_counts_pieces_whose_latest_photo_job_failed_for_good()
    {
        using var store = new TestDb();
        var (garments, db) = Service(store);
        await using var _ = db;
        var twice = Wardrobe.Piece("Chelsea boots", "boots", owner: Adam);
        var fixedLater = Wardrobe.Piece("Plaid belt bag", "bag", owner: Adam);
        var busy = Wardrobe.Piece("Dress watch", "watch", owner: Adam);
        var legacy = Wardrobe.Piece("Navy chinos", "chinos", owner: Adam);
        var hasPhoto = Wardrobe.Piece("Oxford shirt", "shirt", owner: Adam);
        var applied = new PhotoRevision { OwnerId = Adam, GarmentId = hasPhoto.Id, Number = 1, Instruction = "x", Status = RevisionStatus.Approved, Method = CatalogMethod.Generated };
        hasPhoto.ApprovedRevisionId = applied.Id;
        db.Garments.AddRange(twice, fixedLater, busy, legacy, hasPhoto);
        db.Revisions.Add(applied);
        db.Jobs.AddRange(
            // One piece that failed twice counts once.
            PhotoJob(twice, "intake", JobStatus.Failed, PhotoFailures.Failed, 0),
            PhotoJob(twice, "revise", JobStatus.Failed, PhotoFailures.Failed, 5),
            // A failure a later job got past isn't one anymore.
            PhotoJob(fixedLater, "intake", JobStatus.Failed, PhotoFailures.Failed, 0),
            PhotoJob(fixedLater, "revise", JobStatus.Succeeded, null, 5),
            // A busy service recovers on its own, including failures from before busy was told apart.
            PhotoJob(busy, "intake", JobStatus.Failed, PhotoFailures.Busy, 0),
            PhotoJob(legacy, "intake", JobStatus.Failed, PhotoFailures.Legacy[0], 0),
            // A redo that failed doesn't matter while the piece has a catalog photo.
            PhotoJob(hasPhoto, "revise", JobStatus.Failed, PhotoFailures.Failed, 0));
        await db.SaveChangesAsync(Ct);

        Assert.Equal([twice.Id], await GarmentService.FailedPhotoGarmentsAsync(db, Ct));

        // Review lists the same piece with its Retry, and leaves the busy ones out.
        var photos = System.Text.Json.JsonSerializer.SerializeToElement(await garments.ListAsync("photos", null, null, null, null));
        var listed = photos.EnumerateArray().ToDictionary(p => p.GetProperty("Id").GetGuid(), p => p.GetProperty("processing").ToString());
        Assert.Equal("failed", listed[twice.Id]);
        Assert.False(listed.ContainsKey(busy.Id) && listed[busy.Id] == "failed");
        Assert.False(listed.ContainsKey(legacy.Id) && listed[legacy.Id] == "failed");

        var retried = System.Text.Json.JsonSerializer.SerializeToElement(await garments.RetryFailedAsync());
        Assert.Equal(1, retried.GetProperty("retried").GetInt32());
        Assert.Empty(await GarmentService.FailedPhotoGarmentsAsync(db, Ct));
    }

    [Fact]
    public void Busy_and_unreachable_services_are_transient_and_turned_down_photos_arent()
    {
        Assert.True(PhotoFailures.IsTransient(new ImageServiceBusyException(HttpStatusCode.TooManyRequests, TimeSpan.FromSeconds(20))));
        Assert.True(PhotoFailures.IsTransient(new HttpRequestException("down", null, HttpStatusCode.ServiceUnavailable)));
        Assert.True(PhotoFailures.IsTransient(new HttpRequestException("no connection")));
        Assert.True(PhotoFailures.IsTransient(new TaskCanceledException("slow", new TimeoutException())));
        Assert.True(PhotoFailures.IsTransient(new Azure.RequestFailedException(503, "blob storage busy")));
        Assert.True(PhotoFailures.IsTransient(new InvalidOperationException("wrapped", new HttpRequestException("busy", null, HttpStatusCode.TooManyRequests))));

        Assert.False(PhotoFailures.IsTransient(new HttpRequestException("bad request", null, HttpStatusCode.BadRequest)));
        Assert.False(PhotoFailures.IsTransient(new Azure.RequestFailedException(403, "forbidden")));
        Assert.False(PhotoFailures.IsTransient(new InvalidOperationException("bug")));

        Assert.True(PhotoFailures.IsTransientError(PhotoFailures.Busy));
        Assert.True(PhotoFailures.IsTransientError(PhotoFailures.Legacy[1]));
        Assert.False(PhotoFailures.IsTransientError(PhotoFailures.Failed));
        Assert.False(PhotoFailures.IsTransientError("Couldn't make a catalog photo: the image service turned this photo down."));
        Assert.False(PhotoFailures.IsTransientError(null));
    }

    [Fact]
    public void Retries_back_off_and_honor_retry_after_within_limits()
    {
        Assert.Equal(TimeSpan.FromMinutes(1), PhotoFailures.RetryDelay(1));
        Assert.Equal(TimeSpan.FromMinutes(4), PhotoFailures.RetryDelay(3));
        Assert.Equal(TimeSpan.FromMinutes(5), PhotoFailures.RetryDelay(4));
        Assert.Equal(TimeSpan.FromSeconds(90), PhotoFailures.RetryDelay(1, TimeSpan.FromSeconds(90)));
        Assert.Equal(TimeSpan.FromMinutes(5), PhotoFailures.RetryDelay(1, TimeSpan.FromHours(1)));

        Assert.Equal(TimeSpan.FromSeconds(5), PhotoFailures.InJobDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(20), PhotoFailures.InJobDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(12), PhotoFailures.InJobDelay(0, TimeSpan.FromSeconds(12)));
        Assert.Equal(TimeSpan.FromSeconds(30), PhotoFailures.InJobDelay(0, TimeSpan.FromMinutes(2)));
    }

    [Fact]
    public async Task Busy_failures_recover_at_start_without_remaking_applied_photos()
    {
        using var store = new TestDb();
        await using var db = store.Open(Adam);
        var draft = Wardrobe.Piece("New loafers", "loafers", owner: Adam);
        draft.Status = GarmentStatus.Draft;
        var redo = Wardrobe.Piece("Grey cardigan", "cardigan", owner: Adam);
        var made = Wardrobe.Piece("White sneakers", "sneakers", owner: Adam);
        var broken = Wardrobe.Piece("Odd photo", "shirt", owner: Adam);
        var applied = new PhotoRevision { OwnerId = Adam, GarmentId = made.Id, Number = 1, Instruction = "x", Status = RevisionStatus.Approved, Method = CatalogMethod.Shop };
        made.ApprovedRevisionId = applied.Id;
        var failedRedo = new PhotoRevision { OwnerId = Adam, GarmentId = redo.Id, Number = 1, Instruction = "x", Status = RevisionStatus.Failed, Error = PhotoFailures.Legacy[0] };
        db.Garments.AddRange(draft, redo, made, broken);
        db.Revisions.AddRange(applied, failedRedo);
        var intake = PhotoJob(draft, "intake", JobStatus.Failed, PhotoFailures.Legacy[0], 0);
        intake.Attempts = 3;
        var revise = PhotoJob(redo, "revise", JobStatus.Failed, PhotoFailures.Legacy[1], 0);
        revise.RevisionId = failedRedo.Id;
        db.Jobs.AddRange(intake, revise,
            PhotoJob(made, "revise", JobStatus.Failed, PhotoFailures.Busy, 0),
            PhotoJob(broken, "intake", JobStatus.Failed, PhotoFailures.Failed, 0));
        await db.SaveChangesAsync(Ct);

        var requeued = await CatalogBackfill.PlanBusyRecoveryAsync(db, room: 10, Ct);

        // A new piece runs its intake again from the start.
        var job = Assert.Single(requeued);
        Assert.Equal(intake.Id, job.Id);
        Assert.Equal((JobStatus.Queued, 0, (string?)null), (job.Status, job.Attempts, job.Error));
        // A piece without a catalog photo is marked for a redo, and its failure no longer reads as one.
        Assert.True(redo.CatalogNeeded);
        Assert.Equal(PhotoFailures.Busy, failedRedo.Error);
        // A piece that already has a catalog photo isn't made again, and a real failure stays a failure.
        Assert.False(made.CatalogNeeded);
        Assert.False(broken.CatalogNeeded);
        Assert.Equal([broken.Id], await GarmentService.FailedPhotoGarmentsAsync(db, Ct));
    }

    [Fact]
    public async Task A_backfill_redo_is_tried_again_only_while_the_service_was_busy()
    {
        using var store = new TestDb();
        await using var db = store.Open(Adam);
        var never = Wardrobe.Piece("Never tried", "shirt", owner: Adam);
        var busy = Wardrobe.Piece("Busy once", "shirt", owner: Adam);
        var turnedDown = Wardrobe.Piece("Turned down", "shirt", owner: Adam);
        var exhausted = Wardrobe.Piece("Busy every time", "shirt", owner: Adam);
        db.Garments.AddRange(never, busy, turnedDown, exhausted);
        Job Backfill(Garment g, int attempt, string error) => new()
        {
            OwnerId = Adam, GarmentId = g.Id, Kind = "revise", Status = JobStatus.Failed, Error = error, RequestId = CatalogBackfill.RequestId(g.Id, attempt),
        };
        db.Jobs.AddRange(
            Backfill(busy, 1, PhotoFailures.Busy),
            Backfill(turnedDown, 1, "Couldn't make a catalog photo: the colors didn't match. Keep the original or ask for another version."));
        for (var i = 1; i <= CatalogBackfill.MaxBackfillTries; i++) db.Jobs.Add(Backfill(exhausted, i, PhotoFailures.Busy));
        await db.SaveChangesAsync(Ct);

        var next = await CatalogBackfill.NextBackfillTriesAsync(db, [never.Id, busy.Id, turnedDown.Id, exhausted.Id], Ct);

        Assert.Equal(new Dictionary<Guid, int> { [never.Id] = 1, [busy.Id] = 2 }, next);
        Assert.Equal($"catalog-backfill:{never.Id}", CatalogBackfill.RequestId(never.Id, 1));
    }
}
