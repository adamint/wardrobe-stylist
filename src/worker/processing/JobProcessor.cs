using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Queues;
using Microsoft.Extensions.Options;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

public sealed partial class JobProcessor(
    CloakroomDb db, BlobServiceClient blobs, QueueServiceClient queues, IHttpClientFactory http, ListingFetcher listings,
    IOptions<WebIqOptions> webIq, IConfiguration config, ILogger<JobProcessor> logger, AiBudget budget)
{
    private BlobContainerClient Container => blobs.GetBlobContainerClient(Blobs.Container);
    private readonly List<string> _uploaded = [];
    // Jobs this job created. Their queue messages go out only after the creating job commits.
    private readonly List<Job> _followUps = [];
    // Blobs whose rows this job removed. They're deleted only once the removal commits.
    private readonly List<string> _deleteAfterCommit = [];
    // Follow-up jobs whose message waits a while before it shows, for example a redo after the image service was busy.
    private readonly Dictionary<Guid, TimeSpan> _followUpDelays = [];

    // How long a job that's retrying waits before its message shows again. Null keeps the queue's visibility timeout.
    public TimeSpan? RetryDelay { get; private set; }

    public async Task<JobOutcome> RunAsync(JobMessage message, int maxAttempts, CancellationToken ct)
    {
        // Scope every query to the job's owner, and refuse a message whose owner doesn't match the job.
        db.CurrentOwnerId = message.OwnerId;
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == message.JobId, ct);
        if (job is null) return JobOutcome.Skipped;
        if (job.Status is JobStatus.Succeeded or JobStatus.Failed) return JobOutcome.Skipped;
        if (job.Status == JobStatus.Running && job.StartedAt > DateTimeOffset.UtcNow.AddMinutes(-5)) return JobOutcome.Busy;

        // Claim the job atomically. The sweep can enqueue a second message for the same job, and two workers
        // reading Queued at the same moment would otherwise both render it.
        var now = DateTimeOffset.UtcNow;
        var staleBefore = now.AddMinutes(-5);
        var claimed = await db.Jobs
            .Where(j => j.Id == job.Id && (j.Status == JobStatus.Queued || (j.Status == JobStatus.Running && j.StartedAt <= staleBefore)))
            .ExecuteUpdateAsync(s => s
                .SetProperty(j => j.Status, JobStatus.Running)
                .SetProperty(j => j.StartedAt, now)
                .SetProperty(j => j.Attempts, j => j.Attempts + 1), ct);
        if (claimed == 0) return JobOutcome.Busy;
        await db.Entry(job).ReloadAsync(ct);
        var started = System.Diagnostics.Stopwatch.StartNew();

        try
        {
            switch (job.Kind)
            {
                case "intake":
                    await IntakeAsync(job, ct);
                    break;
                case "revise":
                    await ReviseAsync(job, ct);
                    break;
                case "promote":
                    await PromoteAsync(job, ct);
                    break;
                case "visualize":
                    await VisualizeAsync(job, ct);
                    break;
                case "listing" or "listing-web":
                    await ListingAsync(job, ct);
                    break;
                case "label":
                    await LabelAsync(job, ct);
                    break;
                case "receipts":
                    await ReceiptsAsync(job, ct);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown job kind {job.Kind}.");
            }
            // Everything the job produced commits together with its success, so a crash before this point leaves nothing half-saved.
            job.Status = JobStatus.Succeeded;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.Error = null;
            if (job.Kind is "intake" or "revise")
            {
                job.Stage = "Done";
                job.Progress = 100;
            }
            // A new piece with nothing left for a person goes to the wardrobe by itself.
            if (job.GarmentId is { } settled && job.Kind is "intake" or "revise" or "listing" or "listing-web" or "label"
                && await db.Garments.FirstOrDefaultAsync(g => g.Id == settled, ct) is { } draft)
                await DraftGate.SettleAsync(db, draft, job.Id, ct);
            await db.SaveChangesAsync(ct);
            _uploaded.Clear();
            await DeleteRemovedBlobsAsync();
            await SendFollowUpsAsync();
            logger.LogInformation("Job {JobId} ({Kind}) finished in {Elapsed} ms", job.Id, job.Kind, started.ElapsedMilliseconds);
            return JobOutcome.Done;
        }
        catch (UnsupportedPhotoException ex)
        {
            await DiscardUploadsAsync();
            _followUps.Clear();
            await FailAsync(job, ex.Message, permanent: true);
            return JobOutcome.Failed;
        }
        catch (DbUpdateConcurrencyException) when (job.Kind == "visualize")
        {
            // The preview row was deleted while the job ran, so there's nothing to publish the result to. Retrying can't help.
            logger.LogInformation("Job {JobId} finished: its preview was deleted mid-job", job.Id);
            await DiscardUploadsAsync();
            _followUps.Clear();
            await FailAsync(job, "The preview was deleted.", permanent: true);
            return JobOutcome.Failed;
        }
        catch (DbUpdateConcurrencyException) when (job.Kind.StartsWith("listing", StringComparison.Ordinal))
        {
            // The person changed the garment while the lookup ran, for example by picking another result. This lookup
            // read the old details, so it gives way: to the newer lookup when one is queued, otherwise to a fresh run.
            await DiscardUploadsAsync();
            _followUps.Clear();
            var newer = await db.Jobs.AnyAsync(j => j.Id != job.Id && j.GarmentId == job.GarmentId && j.Kind.StartsWith("listing")
                && j.Status == JobStatus.Queued, ct);
            if (newer)
            {
                logger.LogInformation("Job {JobId} gave way to a newer lookup", job.Id);
                await FailAsync(job, "A newer lookup replaced this one.", permanent: true);
                return JobOutcome.Failed;
            }
            var permanent = job.Attempts >= maxAttempts;
            await FailAsync(job, permanent ? "The garment kept changing. Press Find it again." : "Retrying.", permanent);
            return permanent ? JobOutcome.Failed : JobOutcome.Retry;
        }
        catch (DbUpdateConcurrencyException) when (job.Kind == "revise")
        {
            // The person decided on this version while it rendered, for example by discarding it. Its status token no
            // longer matches, so nothing from this run was saved. A version that's no longer waiting finishes quietly.
            await DiscardUploadsAsync();
            _followUps.Clear();
            db.ChangeTracker.Clear();
            var revision = await db.Revisions.AsNoTracking().FirstOrDefaultAsync(r => r.Id == job.RevisionId, CancellationToken.None);
            if (revision?.Status != RevisionStatus.Pending)
            {
                var done = await db.Jobs.FirstAsync(j => j.Id == job.Id, CancellationToken.None);
                done.Status = JobStatus.Succeeded;
                done.CompletedAt = DateTimeOffset.UtcNow;
                done.Error = null;
                await db.SaveChangesAsync(CancellationToken.None);
                logger.LogInformation("Job {JobId} finished: its photo version was decided mid-job", job.Id);
                return JobOutcome.Done;
            }
            var permanent = job.Attempts >= maxAttempts;
            await FailAsync(job, permanent ? PhotoFailures.Failed : "Retrying.", permanent);
            return permanent ? JobOutcome.Failed : JobOutcome.Retry;
        }
        catch (DbUpdateConcurrencyException) when (job.Kind == "receipts")
        {
            // The garment changed while its receipt was read, usually because its listing lookup saved first. Read it again on fresh details.
            await DiscardUploadsAsync();
            _followUps.Clear();
            var permanent = job.Attempts >= maxAttempts;
            await FailAsync(job, permanent ? "The piece kept changing. Add the receipt again from the garment page." : "Retrying.", permanent);
            return permanent ? JobOutcome.Failed : JobOutcome.Retry;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // The worker is shutting down. This attempt's uploads go, and the job waits for the next worker.
            await DiscardUploadsAsync();
            _followUps.Clear();
            await FailAsync(job, "Retrying.", permanent: false);
            throw;
        }
        catch (Exception ex)
        {
            // A timeout (an OperationCanceledException that isn't shutdown) ends like any other error, so the job
            // reaches retry or failed instead of staying "running" while the page waits for it.
            var timedOut = ex is OperationCanceledException;
            logger.LogWarning(ex, "Job {JobId} {Reason} on attempt {Attempt}", job.Id, timedOut ? "timed out" : "failed", job.Attempts);
            await DiscardUploadsAsync();
            _followUps.Clear();
            _followUpDelays.Clear();
            // A busy or briefly unavailable service gets more tries, spaced out, before a photo job gives up.
            var photo = PhotoFailures.JobKinds.Contains(job.Kind);
            var transient = photo && PhotoFailures.IsTransient(ex);
            // Listing lookups call shops and paid search, so a failure isn't retried; "Find it again" runs one more time.
            var permanent = job.Attempts >= (transient ? PhotoFailures.TransientAttempts : maxAttempts)
                || job.Kind.StartsWith("listing", StringComparison.Ordinal) || job.Kind == "receipts";
            if (!permanent)
            {
                if (transient) RetryDelay = PhotoFailures.RetryDelay(job.Attempts, (ex as ImageServiceBusyException)?.RetryAfter);
                await FailAsync(job, "Retrying.", permanent: false);
                return JobOutcome.Retry;
            }
            if (transient)
            {
                // Still busy after every try. The piece keeps its photo and is marked for a catalog redo, which runs later on its own.
                await FailAsync(job, PhotoFailures.Busy, permanent: true);
                await MarkCatalogNeededAsync(job.GarmentId);
                return JobOutcome.Failed;
            }
            var error = timedOut && !photo ? "That took too long. Retry from the garment page, or keep the original." : PhotoFailures.Failed;
            await FailAsync(job, error, permanent: true);
            return JobOutcome.Failed;
        }
    }

    // Blobs written by a job that didn't commit have no rows pointing at them. Remove them so retries don't pile up orphans.
    private async Task DiscardUploadsAsync()
    {
        foreach (var name in _uploaded)
        {
            try { await Container.GetBlobClient(name).DeleteIfExistsAsync(); }
            catch (Exception ex) { logger.LogWarning(ex, "Couldn't delete orphaned blob {Blob}", name); }
        }
        _uploaded.Clear();
        _deleteAfterCommit.Clear();
    }

    private async Task DeleteRemovedBlobsAsync()
    {
        foreach (var name in _deleteAfterCommit)
        {
            try { await Container.GetBlobClient(name).DeleteIfExistsAsync(); }
            catch (Exception ex) { logger.LogWarning(ex, "Couldn't delete unused blob {Blob}", name); }
        }
        _deleteAfterCommit.Clear();
    }

    // Stores a photo with its thumbnail as one unit. When either upload fails or times out, both go, rows and blobs,
    // so a job that carries on afterwards never commits a photo without its thumbnail.
    // Returns null, storing nothing, when the photo and its thumbnail don't fit in the person's storage.
    private async Task<MediaAsset?> StorePhotoAsync(Guid ownerId, Guid garmentId, string kind, byte[] bytes, Photo image, string contentType,
        string sha256, string sourceUrl, CancellationToken ct)
    {
        var thumbnail = Imaging.Thumbnail(image);
        if (!await HasRoomAsync(bytes.Length + thumbnail.Length, kind, ct)) return null;
        var before = _uploaded.Count;
        try
        {
            var asset = await StoreAsync(ownerId, garmentId, kind, bytes, null, ct, image.Width, image.Height, contentType, sha256, sourceUrl);
            await StoreAsync(ownerId, garmentId, "thumbnail", thumbnail, asset.Id.ToString(), ct);
            return asset;
        }
        catch
        {
            foreach (var name in _uploaded.Skip(before).ToList())
            {
                foreach (var row in db.ChangeTracker.Entries<MediaAsset>().Where(e => e.Entity.BlobName == name).ToList())
                    row.State = EntityState.Detached;
                _uploaded.Remove(name);
                try { await Container.GetBlobClient(name).DeleteIfExistsAsync(); }
                catch (Exception ex) { logger.LogWarning(ex, "Couldn't delete unfinished blob {Blob}", name); }
            }
            throw;
        }
    }

    // Everything the worker writes (shop photos, thumbnails, catalog edits, previews) is checked against the person's
    // storage, counting what this job added but hasn't saved yet. Pass every file of one unit (a photo and its thumbnail)
    // together. It's a soft limit: another job or upload at the same moment can see the same room left.
    private async Task<bool> HasRoomAsync(long bytes, string what, CancellationToken ct)
    {
        var quota = config.GetValue<long?>("Cloakroom:StorageQuotaBytes") ?? StorageLimit.DefaultQuotaBytes;
        var used = await db.Media.SumAsync(m => (long?)m.Size, ct) ?? 0;
        var pending = db.ChangeTracker.Entries<MediaAsset>().Where(e => e.State == EntityState.Added).Sum(e => e.Entity.Size);
        if (used + pending + bytes <= quota) return true;
        logger.LogInformation("Skipped storing a {What}: the account's storage is about full", what);
        return false;
    }

    private async Task DropAsync(MediaAsset asset)
    {
        db.Media.Remove(asset);
        _uploaded.Remove(asset.BlobName);
        try { await Container.GetBlobClient(asset.BlobName).DeleteIfExistsAsync(); }
        catch (Exception ex) { logger.LogWarning(ex, "Couldn't delete unused blob {Blob}", asset.BlobName); }
    }

    private async Task FailAsync(Job job, string error, bool permanent)
    {
        db.ChangeTracker.Clear();
        var fresh = await db.Jobs.FirstAsync(j => j.Id == job.Id);
        fresh.Status = permanent ? JobStatus.Failed : JobStatus.Queued;
        fresh.Error = error;
        fresh.CompletedAt = permanent ? DateTimeOffset.UtcNow : null;
        if (permanent && fresh.RevisionId is { } rid && await db.Revisions.FirstOrDefaultAsync(r => r.Id == rid) is { Status: RevisionStatus.Pending } revision)
        {
            revision.Status = RevisionStatus.Failed;
            revision.Error = error;
        }
        if (permanent && fresh.VisualizationId is { } vid && await db.Visualizations.FirstOrDefaultAsync(v => v.Id == vid) is { } preview)
        {
            preview.Status = "failed";
            preview.Notes = error;
        }
        if (permanent && fresh.Kind.StartsWith("listing", StringComparison.Ordinal) && fresh.GarmentId is { } gid
            && await db.Garments.FirstOrDefaultAsync(g => g.Id == gid) is { ListingStatus: "searching" } garment)
        {
            garment.ListingStatus = "not-found";
            garment.ListingNote = "Couldn't reach the shop just now. Press Find it again to try once more.";
        }
        if (permanent && fresh.Kind == "receipts") await FailReceiptAsync(fresh.Id);
        await db.SaveChangesAsync();
    }

    private async Task MarkCatalogNeededAsync(Guid? garmentId)
    {
        if (garmentId is not { } id || await db.Garments.FirstOrDefaultAsync(g => g.Id == id) is not { } garment) return;
        var revisions = await db.Revisions.Where(r => r.GarmentId == id).ToListAsync();
        if (CatalogProgress.Of(garment, revisions, intakeRunning: false) != CatalogPhotoState.Needed) return;
        garment.CatalogNeeded = true;
        await db.SaveChangesAsync();
    }

    private async Task IntakeAsync(Job job, CancellationToken ct)
    {
        var garment = await db.Garments.FirstOrDefaultAsync(g => g.Id == job.GarmentId, ct);
        if (garment?.OriginalAssetId is null) return;
        var original = await db.Media.FirstAsync(m => m.Id == garment.OriginalAssetId, ct);
        var bytes = await ReadAsync(original.BlobName, ct);

        using var image = Imaging.Load(bytes);
        original.Width = image.Width;
        original.Height = image.Height;

        // Thumbnail of the original, used until a catalog photo is approved. With no room, lists show the original instead.
        var originalThumb = Imaging.Thumbnail(image);
        if (await HasRoomAsync(originalThumb.Length, "thumbnail", ct))
            await StoreAsync(job.OwnerId, garment.Id, "thumbnail", originalThumb, "original", ct);
        await GarmentDisplay.ApplyAsync(db, garment, ct);

        // Proposed labels. Fields the person already confirmed only get suggestions.
        var analysis = Imaging.Analyze(image);
        Propose(garment, "color", analysis.ColorName, analysis.ColorConfidence);
        Propose(garment, "pattern", analysis.Pattern, analysis.PatternConfidence);
        var hasTagPhoto = await db.Media.AnyAsync(m => m.GarmentId == garment.Id && (m.View == "label" || m.View == "tag"), ct);
        if (LabelAi.AlreadyLabeled(garment, hasTagPhoto))
        {
            logger.LogInformation("Garment {GarmentId} arrived labeled, so the labeling model is skipped", garment.Id);
            // Labeling would have tagged dance sneakers or running shoes with their activity, so do that here.
            Specialty.Tag(garment, "photo");
        }
        else
        {
            var labeling = System.Diagnostics.Stopwatch.StartNew();
            await LabelWithAiAsync(garment, job.OwnerId, ct);
            logger.LogInformation("Labeled garment {GarmentId} in {Ms} ms", garment.Id, labeling.ElapsedMilliseconds);
        }
        if (string.IsNullOrWhiteSpace(garment.Name) && !garment.ConfirmedFields.Contains("name"))
        {
            garment.Name = DefaultName(garment);
        }
        garment.UpdatedAt = DateTimeOffset.UtcNow;

        // A catalog photo ChatGPT drew and handed in with the piece is checked rather than made again. If it's turned
        // down, the pipeline makes its own as usual, so the piece still gets one.
        var revisions = await db.Revisions.Where(r => r.GarmentId == garment.Id).ToListAsync(ct);
        await CheckHandedInAsync(revisions, garment, job.Id, ct);

        // First catalog draft, unless a revision already exists (for example from a retried job, or a photo ChatGPT handed in
        // since this job started) other than a turned-down handed-in one. Read again so a hand-in during labeling counts.
        revisions = await db.Revisions.Where(r => r.GarmentId == garment.Id).ToListAsync(ct);
        if (!revisions.Any(r => !CatalogSubmission.Hidden(r)))
        {
            var revision = new PhotoRevision
            {
                OwnerId = job.OwnerId,
                GarmentId = garment.Id,
                Number = revisions.Count == 0 ? 1 : revisions.Max(r => r.Number) + 1,
                Instruction = "Initial catalog edit",
                Presentation = garment.Presentation,
                JobId = job.Id,
            };
            db.Revisions.Add(revision);
            // A first photo that can't be made doesn't undo the labels: the version fails with its reason and the piece carries on.
            try { await RenderRevisionAsync(revision, garment, new EditOptions(), ct, jobId: job.Id, intake: true); }
            catch (CatalogDeferredException ex)
            {
                // No AI right now: the piece shows its original photo, with nothing made, until a redo can make a real one.
                logger.LogInformation("No catalog photo for garment {GarmentId} yet: {Reason}", garment.Id, ex.Message);
                db.Revisions.Remove(revision);
                garment.CatalogNeeded = true;
            }
            catch (UnsupportedPhotoException ex)
            {
                revision.Status = RevisionStatus.Failed;
                revision.Error = ex.Message;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && (ex is HttpRequestException or OperationCanceledException or TimeoutException) && PhotoFailures.IsTransient(ex))
            {
                // The image service is busy or slow. The labels are kept, and the photo is made by a redo that retries on its own.
                logger.LogInformation("The image service was busy for garment {GarmentId}, so its catalog photo is queued again: {Reason}", garment.Id, ex.Message);
                db.Revisions.Remove(revision);
                garment.CatalogNeeded = true;
                QueueFollowUpRedo(garment, job, revision.Number, (ex as ImageServiceBusyException)?.RetryAfter);
            }
        }

        // With labels in place, look for the shop listing once. The free sources only; web search waits for the person.
        if (garment.ListingStatus == "none") QueueFollowUpListing(garment, job.OwnerId);
    }

    // Checks a catalog photo that came in with this job (from ChatGPT, or a generated image that had been the piece's
    // main photo) the same way as Cloakroom's own, and applies it if it passes. The handed-in file is dropped either way.
    private async Task CheckHandedInAsync(List<PhotoRevision> revisions, Garment garment, Guid jobId, CancellationToken ct)
    {
        if (CatalogSubmission.WaitingForIntake(revisions, jobId) is not { } handedIn) return;
        try { await RenderRevisionAsync(handedIn, garment, new EditOptions(), ct, jobId: jobId); }
        catch (CatalogDeferredException ex)
        {
            logger.LogInformation("Handed-in photo for garment {GarmentId} wasn't used: {Reason}", garment.Id, ex.Message);
            handedIn.Status = RevisionStatus.Discarded;
            handedIn.Error = ex.Message.Length <= 500 ? ex.Message : ex.Message[..497] + "...";
        }
        if (handedIn.SourceAssetId is { } submitted
            && await db.Media.FirstOrDefaultAsync(m => m.Id == submitted && m.Kind == CatalogSubmission.AssetKind, ct) is { } used)
            await DropAsync(used);
    }

    // After a piece's extra photo became its main photo: a thumbnail of the new one replaces the old, and the image
    // that used to be the main photo is checked as a catalog photo. Only a piece left with no catalog photo at all is
    // marked to get one, so nothing is made twice.
    private async Task PromoteAsync(Job job, CancellationToken ct)
    {
        var garment = await db.Garments.FirstOrDefaultAsync(g => g.Id == job.GarmentId, ct);
        if (garment?.OriginalAssetId is null) return;
        var original = await db.Media.FirstAsync(m => m.Id == garment.OriginalAssetId, ct);
        using (var image = Imaging.Load(await ReadAsync(original.BlobName, ct)))
        {
            original.Width = image.Width;
            original.Height = image.Height;
            var thumb = Imaging.Thumbnail(image);
            if (await HasRoomAsync(thumb.Length, "thumbnail", ct))
                await StoreAsync(job.OwnerId, garment.Id, "thumbnail", thumb, "original", ct);
        }
        foreach (var old in await db.Media.Where(m => m.GarmentId == garment.Id && m.Kind == "thumbnail" && m.View == "replaced-original").ToListAsync(ct))
            await DropAsync(old);

        var revisions = await db.Revisions.Where(r => r.GarmentId == garment.Id).ToListAsync(ct);
        await CheckHandedInAsync(revisions, garment, job.Id, ct);
        if (CatalogProgress.Of(garment, revisions, intakeRunning: false) == CatalogPhotoState.Needed) garment.CatalogNeeded = true;
        garment.UpdatedAt = DateTimeOffset.UtcNow;
        await GarmentDisplay.ApplyAsync(db, garment, ct);
    }

    private void QueueFollowUpRedo(Garment garment, Job job, int number, TimeSpan? retryAfter)
    {
        var revision = new PhotoRevision
        {
            OwnerId = job.OwnerId, GarmentId = garment.Id, Number = number, Instruction = CatalogPlan.RedoInstruction, Presentation = garment.Presentation,
        };
        var redo = new Job { OwnerId = job.OwnerId, Kind = "revise", GarmentId = garment.Id, RevisionId = revision.Id, RequestId = $"catalog-busy:{job.Id:N}" };
        revision.JobId = redo.Id;
        db.Revisions.Add(revision);
        db.Jobs.Add(redo);
        _followUps.Add(redo);
        // Under the sweep's three minutes for a queued job that was never picked up.
        var wait = PhotoFailures.RetryDelay(1, retryAfter);
        _followUpDelays[redo.Id] = wait > TimeSpan.FromMinutes(2) ? TimeSpan.FromMinutes(2) : wait;
    }

    private void QueueFollowUpListing(Garment garment, Guid ownerId)
    {
        var listing = new Job { OwnerId = ownerId, Kind = "listing", GarmentId = garment.Id, RequestId = $"listing-{Guid.CreateVersion7():N}" };
        db.Jobs.Add(listing);
        _followUps.Add(listing);
        garment.ListingStatus = "searching";
        garment.ListingNote = "Looking for the shop listing.";
    }

    private async Task SendFollowUpsAsync()
    {
        var queue = queues.GetQueueClient(Blobs.JobQueue);
        foreach (var next in _followUps)
        {
            // If this fails the sweep sends it later, because the row is already queued.
            try
            {
                await queue.SendMessageAsync(Convert.ToBase64String(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new JobMessage(next.Id, next.OwnerId))),
                    visibilityTimeout: _followUpDelays.TryGetValue(next.Id, out var wait) ? wait : null);
            }
            catch (Exception ex) { logger.LogWarning(ex, "Couldn't enqueue follow-up job {JobId}", next.Id); }
        }
        _followUps.Clear();
        _followUpDelays.Clear();
    }

    private async Task ReviseAsync(Job job, CancellationToken ct)
    {
        var revision = await db.Revisions.FirstOrDefaultAsync(r => r.Id == job.RevisionId, ct);
        // A discarded or superseded request finishes quietly and never touches the garment.
        if (revision is null || revision.Status != RevisionStatus.Pending) return;
        var garment = await db.Garments.FirstAsync(g => g.Id == revision.GarmentId, ct);
        var options = EditOptions.Parse(revision.Instruction, revision.Presentation);
        var colorway = CatalogPlan.IsRedo(revision.Instruction) ? await RefreshColorwayImagesAsync(garment, ct) : null;
        try { await RenderRevisionAsync(revision, garment, options, ct, colorway, job.Id); }
        catch (CatalogDeferredException ex) when (revision.SourceAssetId is not null)
        {
            // The shop photo keeps showing as it is, or a photo ChatGPT handed in is turned down with the reasons.
            // Either way the garment is unchanged and nothing failed that a person needs to look at.
            logger.LogInformation("Photo {SourceAssetId} for garment {GarmentId} wasn't used: {Reason}", revision.SourceAssetId, garment.Id, ex.Message);
            revision.Status = RevisionStatus.Discarded;
            revision.Error = ex.Message.Length <= 500 ? ex.Message : ex.Message[..497] + "...";
        }
        // A handed-in photo is only needed until it's checked; the version kept is stored on its own.
        if (CatalogSubmission.Is(revision.Instruction) && revision.SourceAssetId is { } handedIn
            && await db.Media.FirstOrDefaultAsync(m => m.Id == handedIn && m.Kind == CatalogSubmission.AssetKind, ct) is { } used)
            await DropAsync(used);
    }

    private async Task RenderRevisionAsync(PhotoRevision revision, Garment garment, EditOptions options, CancellationToken ct, HashSet<Guid>? colorway = null,
        Guid? jobId = null, bool intake = false)
    {
        var (edited, notes, method) = await MakeCatalogPhotoAsync(revision, garment, options, colorway, ct, jobId, intake);
        using (edited)
        {
            await ReportAsync(jobId, "Saving", 95, ct);
            // Catalog photos keep their transparency (WebP). Places that need an opaque picture (chat images) use the flat thumbnail.
            var transparent = edited.HasTransparency();
            var fullBytes = transparent ? edited.Encode(PhotoFormat.Webp, 92) : edited.Encode(PhotoFormat.Jpeg, 90);
            var fullType = transparent ? Imaging.WebpType : "image/jpeg";
            var (thumbBytes, thumbType) = Imaging.ThumbnailWithType(edited);
            var flatBytes = transparent ? Imaging.FlatThumbnail(edited) : null;
            if (!await HasRoomAsync(fullBytes.Length + thumbBytes.Length + (flatBytes?.Length ?? 0), "catalog edit", ct))
            {
                // The garment keeps its current photo; the person sees why this version didn't arrive.
                revision.Status = RevisionStatus.Failed;
                revision.Error = StorageLimit.Full;
                return;
            }
            var asset = await StoreAsync(revision.OwnerId, revision.GarmentId, "draft", fullBytes, null, ct, edited.Width, edited.Height, fullType);
            var thumb = await StoreAsync(revision.OwnerId, revision.GarmentId, "thumbnail", thumbBytes, revision.Id.ToString(), ct, contentType: thumbType);
            var flat = flatBytes is null ? null : await StoreAsync(revision.OwnerId, revision.GarmentId, "thumbnail", flatBytes, CatalogMethod.FlatView(revision.Id), ct);

            // Re-read the status: the person may have discarded this request while it rendered.
            // A revision this job just added has no row yet, so there's nothing to re-read.
            if (db.Entry(revision).State != EntityState.Added)
            {
                await db.Entry(revision).ReloadAsync(ct);
                if (revision.Status != RevisionStatus.Pending)
                {
                    await DropAsync(asset);
                    await DropAsync(thumb);
                    if (flat is not null) await DropAsync(flat);
                    return;
                }
            }

            revision.AssetId = asset.Id;
            revision.Notes = notes.Length <= 500 ? notes : notes[..497] + "...";
            revision.Method = method;
            revision.Status = RevisionStatus.Ready;

            // Older drafts waiting for review are replaced by this one.
            var older = await db.Revisions.Where(r => r.GarmentId == revision.GarmentId && r.Id != revision.Id && r.Status == RevisionStatus.Ready && r.Number < revision.Number).ToListAsync(ct);
            foreach (var r in older) r.Status = RevisionStatus.Superseded;

            // A photo that passed its checks becomes the piece's photo right away. The one before stays in the history,
            // so going back to it or to the original is one tap. Cleanup-only versions wait for the person.
            if (CatalogMethod.AutoApproves(method))
            {
                var previous = await db.Revisions.Where(r => r.GarmentId == revision.GarmentId && r.Id != revision.Id && r.Status == RevisionStatus.Approved).ToListAsync(ct);
                foreach (var p in previous) p.Status = RevisionStatus.Superseded;
                revision.Status = RevisionStatus.Approved;
                revision.DecidedAt = DateTimeOffset.UtcNow;
                garment.ApprovedRevisionId = revision.Id;
                garment.UseOriginal = false;
                garment.ImageSource = "photo";
                garment.CatalogNeeded = false;
                garment.UpdatedAt = DateTimeOffset.UtcNow;
                await GarmentDisplay.ApplyAsync(db, garment, ct);
            }
        }
    }

    private static void Propose(Garment g, string field, string? value, double confidence) =>
        AutoLabels.Apply(g, field, value, "photo", confidence);

    private static string DefaultName(Garment g) => Naming.Default(g);

    private async Task<byte[]> ReadAsync(string blobName, CancellationToken ct)
    {
        var result = await Container.GetBlobClient(blobName).DownloadContentAsync(ct);
        return result.Value.Content.ToArray();
    }

    private async Task<MediaAsset> StoreAsync(Guid ownerId, Guid? garmentId, string kind, byte[] bytes, string? view, CancellationToken ct,
        int? width = null, int? height = null, string contentType = "image/jpeg", string? sha256 = null, string? sourceUrl = null)
    {
        var name = $"{ownerId:N}/{kind}/{Guid.CreateVersion7():N}";
        _uploaded.Add(name);
        await Container.GetBlobClient(name).UploadAsync(new BinaryData(bytes), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
        var asset = new MediaAsset
        {
            OwnerId = ownerId, GarmentId = garmentId, Kind = kind, BlobName = name, ContentType = contentType,
            Size = bytes.Length, View = view, Width = width, Height = height, Sha256 = sha256, SourceUrl = sourceUrl,
        };
        db.Media.Add(asset);
        return asset;
    }
}

