using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Cloakroom.Worker;

public sealed partial class JobProcessor(CloakroomDb db, BlobServiceClient blobs, IHttpClientFactory http, IConfiguration config, ILogger<JobProcessor> logger)
{
    private BlobContainerClient Container => blobs.GetBlobContainerClient(Blobs.Container);

    public async Task<JobOutcome> RunAsync(JobMessage message, int maxAttempts, CancellationToken ct)
    {
        // Scope every query to the job's owner, and refuse a message whose owner doesn't match the job.
        db.CurrentOwnerId = message.OwnerId;
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == message.JobId, ct);
        if (job is null) return JobOutcome.Skipped;
        if (job.Status is JobStatus.Succeeded or JobStatus.Failed) return JobOutcome.Skipped;
        if (job.Status == JobStatus.Running && job.StartedAt > DateTimeOffset.UtcNow.AddMinutes(-5)) return JobOutcome.Busy;

        job.Status = JobStatus.Running;
        job.StartedAt = DateTimeOffset.UtcNow;
        job.Attempts++;
        await db.SaveChangesAsync(ct);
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
                case "visualize":
                    await VisualizeAsync(job, ct);
                    break;
                default:
                    throw new InvalidOperationException($"Unknown job kind {job.Kind}.");
            }
            job.Status = JobStatus.Succeeded;
            job.CompletedAt = DateTimeOffset.UtcNow;
            job.Error = null;
            await db.SaveChangesAsync(ct);
            logger.LogInformation("Job {JobId} ({Kind}) finished in {Elapsed} ms", job.Id, job.Kind, started.ElapsedMilliseconds);
            return JobOutcome.Done;
        }
        catch (UnsupportedPhotoException ex)
        {
            await FailAsync(job, ex.Message, permanent: true);
            return JobOutcome.Failed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Job {JobId} failed on attempt {Attempt}", job.Id, job.Attempts);
            var permanent = job.Attempts >= maxAttempts;
            await FailAsync(job, permanent ? "Processing failed. Retry from the garment page, or keep the original." : "Retrying.", permanent);
            return permanent ? JobOutcome.Failed : JobOutcome.Retry;
        }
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

        // Thumbnail of the original, used until a catalogue photo is approved.
        var thumb = await StoreAsync(job.OwnerId, garment.Id, "thumbnail", Imaging.Thumbnail(image), "original", ct);
        if (garment.ApprovedRevisionId is null) garment.ThumbnailAssetId = thumb.Id;

        // Proposed labels. Fields the person already confirmed only get suggestions.
        var analysis = Imaging.Analyze(image);
        Propose(garment, "color", analysis.ColorName, analysis.ColorConfidence);
        Propose(garment, "pattern", analysis.Pattern, analysis.PatternConfidence);
        if (string.IsNullOrWhiteSpace(garment.Name) && !garment.ConfirmedFields.Contains("name"))
        {
            garment.Name = DefaultName(garment);
        }
        garment.UpdatedAt = DateTimeOffset.UtcNow;

        // First catalogue draft, unless a revision already exists (for example from a retried job).
        if (!await db.Revisions.AnyAsync(r => r.GarmentId == garment.Id, ct))
        {
            var revision = new PhotoRevision
            {
                OwnerId = job.OwnerId,
                GarmentId = garment.Id,
                Number = 1,
                Instruction = "Initial catalogue edit",
                Presentation = garment.Presentation,
                JobId = job.Id,
            };
            db.Revisions.Add(revision);
            await RenderRevisionAsync(revision, image, new EditOptions(), ct);
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task ReviseAsync(Job job, CancellationToken ct)
    {
        var revision = await db.Revisions.FirstOrDefaultAsync(r => r.Id == job.RevisionId, ct);
        // A discarded or superseded request finishes quietly and never touches the garment.
        if (revision is null || revision.Status != RevisionStatus.Pending) return;
        var garment = await db.Garments.FirstAsync(g => g.Id == revision.GarmentId, ct);
        var original = await db.Media.FirstAsync(m => m.Id == garment.OriginalAssetId, ct);
        using var image = Imaging.Load(await ReadAsync(original.BlobName, ct));
        var options = EditOptions.Parse(revision.Instruction, revision.Presentation);
        await RenderRevisionAsync(revision, image, options, ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task RenderRevisionAsync(PhotoRevision revision, SixLabors.ImageSharp.Image<Rgba32> image, EditOptions options, CancellationToken ct)
    {
        var (edited, notes) = Imaging.Catalogue(image, options);
        using (edited)
        {
            using var full = new MemoryStream();
            await Imaging.SaveJpegAsync(edited, full, ct);
            var asset = await StoreAsync(revision.OwnerId, revision.GarmentId, "draft", full.ToArray(), null, ct, edited.Width, edited.Height);
            using var thumbImage = edited.Clone(_ => { });
            await StoreAsync(revision.OwnerId, revision.GarmentId, "thumbnail", Imaging.Thumbnail(thumbImage), revision.Id.ToString(), ct);

            // Re-read the status: the person may have discarded this request while it rendered.
            await db.Entry(revision).ReloadAsync(ct);
            if (revision.Status != RevisionStatus.Pending) return;

            revision.AssetId = asset.Id;
            revision.Notes = notes;
            revision.Status = RevisionStatus.Ready;

            // Older drafts waiting for review are replaced by this one. Approved photos are never touched.
            var older = await db.Revisions.Where(r => r.GarmentId == revision.GarmentId && r.Id != revision.Id && r.Status == RevisionStatus.Ready && r.Number < revision.Number).ToListAsync(ct);
            foreach (var r in older) r.Status = RevisionStatus.Superseded;
        }
    }

    private static void Propose(Garment g, string field, string? value, double confidence)
    {
        if (value is null) return;
        if (g.ConfirmedFields.Contains(field))
        {
            var current = field == "color" ? g.Color : g.Pattern;
            if (!string.Equals(current, value, StringComparison.OrdinalIgnoreCase))
            {
                g.Suggestions.RemoveAll(s => s.Field == field);
                g.Suggestions.Add(new LabelSuggestion { Field = field, Value = value, Source = "photo", Confidence = confidence });
            }
            return;
        }
        if (field == "color") g.Color = value;
        if (field == "pattern") g.Pattern = value;
    }

    private static string DefaultName(Garment g)
    {
        var parts = new[] { g.Color, g.Pattern is "solid" ? null : g.Pattern, g.Category is "unknown" ? "garment" : g.Category }.Where(p => !string.IsNullOrWhiteSpace(p));
        var name = string.Join(' ', parts);
        return name.Length == 0 ? "Untitled garment" : char.ToUpperInvariant(name[0]) + name[1..];
    }

    private async Task<byte[]> ReadAsync(string blobName, CancellationToken ct)
    {
        var result = await Container.GetBlobClient(blobName).DownloadContentAsync(ct);
        return result.Value.Content.ToArray();
    }

    private async Task<MediaAsset> StoreAsync(Guid ownerId, Guid? garmentId, string kind, byte[] bytes, string? view, CancellationToken ct, int? width = null, int? height = null)
    {
        var name = $"{ownerId:N}/{kind}/{Guid.CreateVersion7():N}";
        await Container.GetBlobClient(name).UploadAsync(new BinaryData(bytes), new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = "image/jpeg" } }, ct);
        var asset = new MediaAsset
        {
            OwnerId = ownerId, GarmentId = garmentId, Kind = kind, BlobName = name, ContentType = "image/jpeg",
            Size = bytes.Length, View = view, Width = width, Height = height,
        };
        db.Media.Add(asset);
        return asset;
    }
}

public sealed class UnsupportedPhotoException(string message) : Exception(message);
