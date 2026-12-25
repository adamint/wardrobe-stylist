using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cloakroom.Api;

public sealed class ServiceException(string message, int status = 400) : Exception(message)
{
    public int Status { get; } = status;
}

public sealed record UploadFile(Stream Content, string FileName, string? View);

public sealed record GarmentPatch(
    string? Name, string? Category, string? Color, string? Pattern, string? Formality,
    List<string>? Seasons, List<string>? Occasions, string? Brand, string? Fabric, string? Size,
    string? StyleCode, string? Notes, string? Presentation, int? ExpectedVersion, string? Fit = null, string? FitNotes = null,
    List<Measurement>? Measurements = null);

// The longest each typed label can be. The web form uses the same numbers.
public static class GarmentLimits
{
    public const int Name = 200;
    public const int Size = 40;
    public const int Label = 100;
    public const int Notes = 2000;
    public const int FitNotes = 500;

    public static string? Check(GarmentPatch p)
    {
        static bool Over(string? s, int max) => s?.Trim().Length > max;
        if (Over(p.Name, Name)) return $"Keep the name under {Name} characters.";
        if (Over(p.Size, Size)) return $"Keep the size under {Size} characters.";
        foreach (var (value, what) in new[] { (p.Color, "color"), (p.Pattern, "pattern"), (p.Brand, "brand"), (p.Fabric, "fabric"), (p.StyleCode, "style code"), (p.Formality, "formality") })
            if (Over(value, Label)) return $"Keep the {what} under {Label} characters.";
        if (Over(p.Notes, Notes)) return $"Keep the notes under {Notes} characters.";
        if (Over(p.FitNotes, FitNotes)) return $"Keep the fit notes under {FitNotes} characters.";
        if (p.Measurements?.Count > 20 || p.Measurements?.Any(m => Over(m?.Name, 40) || Over(m?.Value, 60)) == true)
            return "Keep each measurement under 60 characters.";
        if (p.Seasons?.Count > 20 || p.Occasions?.Count > 30 || (p.Seasons ?? []).Concat(p.Occasions ?? []).Any(v => v?.Length > 60))
            return "Pick seasons and occasions from the list.";
        return null;
    }
}

public sealed record PromoteInput(bool PreviousIsGenerated);

public sealed partial class GarmentService(
    CloakroomDb db, CurrentAccount current, MediaStore media, JobQueue queue, LinkBuilder links,
    IHttpClientFactory http, IOptions<CloakroomOptions> options, IOptions<WebIqOptions> webIq, ILogger<GarmentService> logger,
    IConfiguration? config = null)
{
    public static readonly string[] LabelFields = ["name", "category", "color", "pattern", "formality", "seasons", "occasions", "brand", "fabric", "size", "styleCode"];

    // What the garment page's Measurements section shows for a category.
    public static object MeasureGuideView(string? category)
    {
        var guide = GarmentMeasures.For(category);
        return new
        {
            names = guide.Names.Select(n => new { name = n, placeholder = GarmentMeasures.Placeholder(n), required = guide.Required.Contains(n) }),
            guide.SizeMeaning,
            guide.SizeExample,
        };
    }

    public async Task<object> ListAsync(string? status, string? category, string? query, string? color, string? occasion, string? missing = null)
    {
        var q = db.Garments.AsNoTracking();
        var failedPhotos = status == "photos" ? await FailedPhotoGarmentsAsync(db) : [];
        var busy = PhotoFailures.TransientErrors;
        q = status switch
        {
            "draft" or "review" => q.Where(g => g.Status == GarmentStatus.Draft),
            // Pieces in the wardrobe whose catalog photo needs a look: a cleanup draft, one being made, the latest attempt
            // failed (not just because a service was busy), its photo couldn't be processed, or it has no photo at all.
            "photos" => q.Where(g => g.Status == GarmentStatus.Active
                && (g.DisplayAssetId == null || failedPhotos.Contains(g.Id)
                    || db.Revisions.Any(r => r.GarmentId == g.Id && (r.Status == RevisionStatus.Ready || r.Status == RevisionStatus.Pending))
                    || db.Revisions.Where(r => r.GarmentId == g.Id).OrderByDescending(r => r.Number)
                        .Select(r => r.Status == RevisionStatus.Failed && (r.Error == null || !busy.Contains(r.Error))).FirstOrDefault())),
            "archived" => q.Where(g => g.Status == GarmentStatus.Archived),
            "all" => q,
            _ => q.Where(g => g.Status == GarmentStatus.Active),
        };
        if (!string.IsNullOrWhiteSpace(category))
        {
            var normalized = Categories.Normalize(category);
            q = q.Where(g => g.Category == normalized);
        }
        if (!string.IsNullOrWhiteSpace(color)) q = q.Where(g => g.Color != null && g.Color.Contains(color));
        if (!string.IsNullOrWhiteSpace(query)) q = Matching(q, query);
        // No cap: a household wardrobe is small, and a cap applied before the occasion filter hid older pieces.
        var items = await q.OrderByDescending(g => g.UpdatedAt).ToListAsync();
        if (!string.IsNullOrWhiteSpace(occasion)) items = items.Where(g => g.Occasions.Contains(occasion, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing == "measurements") items = items.Where(GarmentMeasures.Missing).ToList();
        var jobs = await ActiveJobsAsync(items.Select(i => i.Id).ToList());
        var drafts = status is "draft" or "review" or "photos" ? await DraftThumbnailsAsync(items.Select(i => i.Id).ToList()) : [];
        return items.Select(g => Summary(g, jobs.GetValueOrDefault(g.Id), drafts.TryGetValue(g.Id, out var draft) ? draft : null)).ToList();
    }

    // The newest catalog draft waiting for a decision, so the review queue shows the photo being reviewed, not the one it replaces.
    private async Task<Dictionary<Guid, Guid>> DraftThumbnailsAsync(List<Guid> ids)
    {
        var ready = await db.Revisions.AsNoTracking()
            .Where(r => ids.Contains(r.GarmentId) && r.Status == RevisionStatus.Ready && r.AssetId != null)
            .Select(r => new { r.GarmentId, r.Id, r.Number, r.AssetId }).ToListAsync();
        var latest = ready.GroupBy(r => r.GarmentId).Select(g => g.MaxBy(r => r.Number)!).ToList();
        if (latest.Count == 0) return [];
        var views = latest.Select(r => r.Id.ToString()).ToList();
        var thumbs = await db.Media.AsNoTracking()
            .Where(m => ids.Contains(m.GarmentId!.Value) && m.Kind == "thumbnail" && m.View != null && views.Contains(m.View))
            .Select(m => new { m.View, m.Id }).ToListAsync();
        var byView = thumbs.GroupBy(t => t.View!).ToDictionary(g => g.Key, g => g.First().Id);
        return latest.ToDictionary(r => r.GarmentId, r => byView.GetValueOrDefault(r.Id.ToString(), r.AssetId!.Value));
    }

    // Every word has to match something about the garment, so "blue striped shirt" doesn't return every shirt.
    internal static IQueryable<Garment> Matching(IQueryable<Garment> q, string query)
    {
        foreach (var word in SearchWords(query))
        {
            q = q.Where(g => g.Name.Contains(word) || g.Category.Contains(word)
                || (g.Brand != null && g.Brand.Contains(word)) || (g.Color != null && g.Color.Contains(word))
                || (g.Pattern != null && g.Pattern.Contains(word)) || (g.Fabric != null && g.Fabric.Contains(word)));
        }
        return q;
    }

    // Lower-cased words with a plural "s" dropped, so "shirts" finds "shirt" and "stripes" finds "striped".
    internal static List<string> SearchWords(string query) =>
        Regex.Split(query.ToLowerInvariant(), @"[^\w&'-]+")
            .Where(w => w.Length > 0)
            .Select(w => w.Length > 3 && w.EndsWith('s') && !w.EndsWith("ss") ? w[..^1] : w)
            .Distinct().Take(8).ToList();

    public object Summary(Garment g, string? jobStatus = null, Guid? draftThumbnail = null) => new
    {
        g.Id,
        g.Name,
        g.Category,
        slot = Slots.ForCategory(g.Category),
        g.Color,
        g.Pattern,
        g.Formality,
        g.Brand,
        g.Size,
        g.Fit,
        g.Seasons,
        g.Occasions,
        status = g.Status.ToString().ToLowerInvariant(),
        image = g.DisplayAssetId is { } d ? links.Media(d) : null,
        thumbnail = (g.ThumbnailAssetId ?? g.DisplayAssetId) is { } t ? links.Media(t) : null,
        draftThumbnail = draftThumbnail is { } dt ? links.Media(dt) : null,
        processing = jobStatus,
        g.ImageSource,
        g.ListingStatus,
        needsAnswer = g.PendingQuestion is not null || SizeQuestions.ShouldAsk(g, jobStatus is "queued" or "running"),
        possibleDuplicate = g.PossibleDuplicateOfId is not null,
        g.WearCount,
        g.LastWornAt,
        g.Version,
        link = links.Garment(g.Id),
    };

    // The jobs that process the garment's photo. Their state is what the photo's status and its Retry button show;
    // shop searches report through ListingStatus instead.
    internal static readonly string[] PhotoJobKinds = PhotoFailures.JobKinds;
    private static readonly string[] CatalogMethods = [CatalogMethod.Generated, CatalogMethod.Shop];

    // Pieces whose photo couldn't be processed: the newest photo job failed for good (not because a service was busy,
    // which recovers on its own) and the piece has no catalog photo. Today counts these and Review lists them with Retry.
    internal static async Task<List<Guid>> FailedPhotoGarmentsAsync(CloakroomDb db, CancellationToken ct = default)
    {
        var failed = await db.Jobs.AsNoTracking()
            .Where(j => j.Status == JobStatus.Failed && j.GarmentId != null && PhotoJobKinds.Contains(j.Kind))
            .Select(j => j.GarmentId!.Value).Distinct().ToListAsync(ct);
        if (failed.Count == 0) return [];
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.GarmentId != null && failed.Contains(j.GarmentId.Value) && PhotoJobKinds.Contains(j.Kind))
            .Select(j => new { GarmentId = j.GarmentId!.Value, j.Status, j.Error, j.CreatedAt }).ToListAsync(ct);
        var latestFailed = jobs.GroupBy(j => j.GarmentId).Select(g => g.MaxBy(j => j.CreatedAt)!)
            .Where(j => j.Status == JobStatus.Failed && !PhotoFailures.IsTransientError(j.Error)).Select(j => j.GarmentId).ToList();
        if (latestFailed.Count == 0) return [];
        return await db.Garments.AsNoTracking()
            .Where(g => latestFailed.Contains(g.Id) && g.Status != GarmentStatus.Archived && !g.UseOriginal
                && !db.Revisions.Any(r => r.Id == g.ApprovedRevisionId && r.Status == RevisionStatus.Approved && r.Method != null && CatalogMethods.Contains(r.Method)))
            .Select(g => g.Id).ToListAsync(ct);
    }

    private async Task<Dictionary<Guid, string>> ActiveJobsAsync(List<Guid> ids)
    {
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.GarmentId != null && ids.Contains(j.GarmentId.Value)
                && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running || j.Status == JobStatus.Failed || PhotoJobKinds.Contains(j.Kind)))
            .OrderBy(j => j.CreatedAt)
            .ToListAsync();
        await queue.ResendStrandedAsync(jobs.Where(j => j.Status is JobStatus.Queued or JobStatus.Running or JobStatus.Failed).ToList(), logger);
        // Only the newest photo job counts: an old failure that a later job got past isn't a failure anymore.
        // Neither is one where a service was busy: the photo is made again later on its own.
        return jobs.Where(j => PhotoJobKinds.Contains(j.Kind))
            .GroupBy(j => j.GarmentId!.Value).Select(g => g.Last())
            .Where(j => j.Status != JobStatus.Succeeded && !(j.Status == JobStatus.Failed && PhotoFailures.IsTransientError(j.Error)))
            .ToDictionary(j => j.GarmentId!.Value, j => j.Status.ToString().ToLowerInvariant());
    }

    public async Task<Garment> FindAsync(Guid id) =>
        await db.Garments.FirstOrDefaultAsync(g => g.Id == id) ?? throw new ServiceException("Garment not found.", 404);

    public async Task<object> DetailAsync(Guid id)
    {
        var g = await FindAsync(id);
        var assets = await db.Media.AsNoTracking().Where(m => m.GarmentId == id).OrderBy(m => m.CreatedAt).ToListAsync();
        var revisions = (await db.Revisions.AsNoTracking().Where(r => r.GarmentId == id).OrderByDescending(r => r.Number).ToListAsync())
            .Where(r => !CatalogSubmission.Hidden(r)).ToList();
        var evidence = await db.Evidence.AsNoTracking().Where(e => e.GarmentId == id).OrderByDescending(e => e.CreatedAt).ToListAsync();
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.GarmentId == id).OrderByDescending(j => j.CreatedAt).Take(10).ToListAsync();
        await queue.ResendStrandedAsync(jobs, logger);
        var duplicate = g.PossibleDuplicateOfId is { } dupId ? await db.Garments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == dupId) : null;
        var outfitCount = await db.Outfits.CountAsync(o => o.Items.Any(i => i.GarmentId == id));

        return new
        {
            g.Id,
            g.Name,
            g.Category,
            slot = Slots.ForCategory(g.Category),
            g.Color,
            g.Pattern,
            g.Formality,
            g.Seasons,
            g.Occasions,
            g.Brand,
            g.Fabric,
            g.Size,
            g.Fit,
            g.FitNotes,
            measurements = g.Measurements.Select(m => new { m.Name, m.Value, m.Source }),
            measureGuide = MeasureGuideView(g.Category),
            g.StyleCode,
            g.Notes,
            g.IntakeDetails,
            sizeQuestion = SizeQuestions.For(g, jobs.Any(j => PhotoJobKinds.Contains(j.Kind) && j.Status is JobStatus.Queued or JobStatus.Running),
                await CanReadTagsAsync()),
            status = g.Status.ToString().ToLowerInvariant(),
            g.Presentation,
            g.UseOriginal,
            g.ConfirmedFields,
            unknownFields = LabelFields.Where(f => IsUnknown(g, f)).ToList(),
            suggestions = g.Suggestions.Select(s => new { s.Field, s.Value, s.Source, s.Confidence }),
            original = g.OriginalAssetId is { } o ? links.Media(o) : null,
            image = g.DisplayAssetId is { } d ? links.Media(d) : null,
            thumbnail = g.ThumbnailAssetId is { } t ? links.Media(t) : null,
            views = assets.Where(a => a.Kind is "original" or "view").Select(a => new { a.Id, a.View, url = links.Media(a.Id), a.Width, a.Height, main = a.Kind == "original" }),
            g.ImageSource,
            g.ListingStatus,
            g.ListingNote,
            listingImages = assets.Where(a => a.Kind == "listing").Select(a => new { a.Id, image = links.Media(a.Id), a.SourceUrl, chosen = a.Id == g.ListingAssetId }),
            approvedRevisionId = g.ApprovedRevisionId,
            revisions = revisions.Select(r => new
            {
                r.Id,
                r.Number,
                r.Instruction,
                r.Presentation,
                status = r.Status.ToString().ToLowerInvariant(),
                image = r.AssetId is { } a ? links.Media(a) : null,
                r.Error,
                r.Notes,
                r.Method,
                r.CreatedAt,
                r.DecidedAt,
            }),
            identification = new
            {
                g.MatchStatus,
                g.MatchReason,
                g.RetailerUrl,
                g.RetailerTitle,
                question = g.PendingQuestion,
                options = g.PendingOptions,
                checkedSources = evidence.Select(e => e.Kind).Distinct(),
                evidence = evidence.Select(e => new
                {
                    e.Id, e.Kind, e.Url, e.Title, e.Retailer, e.Sku, e.Color, e.Size, e.OrderDate, e.Notes, e.Status, e.ImageUrl, e.Price,
                    image = e.AssetId is { } a ? links.Media(a) : null,
                }),
            },
            duplicateOf = duplicate is null ? null : new { duplicate.Id, duplicate.Name, image = (duplicate.ThumbnailAssetId ?? duplicate.DisplayAssetId) is { } di ? links.Media(di) : null },
            jobs = jobs.Select(j => new { j.Id, j.Kind, j.RevisionId, status = j.Status.ToString().ToLowerInvariant(), j.Error, j.Attempts, j.Stage, j.Progress, j.CreatedAt, j.CompletedAt }),
            autoFilled = g.AutoFilled.Select(a => new { a.Field, a.Value, a.Previous, a.Source, a.At }),
            g.CatalogNeeded,
            g.WearCount,
            g.LastWornAt,
            outfitCount,
            g.Version,
            g.CreatedAt,
            g.UpdatedAt,
            link = links.Garment(g.Id),
        };
    }

    private static bool IsUnknown(Garment g, string field) => field switch
    {
        "name" => string.IsNullOrWhiteSpace(g.Name),
        "category" => g.Category is "unknown" or "",
        "color" => g.Color is null,
        "pattern" => g.Pattern is null,
        "formality" => g.Formality is null,
        "seasons" => g.Seasons.Count == 0,
        "occasions" => g.Occasions.Count == 0,
        "brand" => g.Brand is null,
        "fabric" => g.Fabric is null,
        "size" => g.Size is null,
        "styleCode" => g.StyleCode is null,
        _ => false,
    };

    public async Task<(Garment Garment, bool Existing)> CreateDraftAsync(IReadOnlyList<UploadFile> files, string requestId, string? category, string? name, CancellationToken ct,
        string? details = null, string? link = null, string? size = null, string? color = null, IntakeExtras? extras = null)
    {
        var hint = ReadIntakeHint(details, link, size, color);
        extras?.Validate();
        if (files.Count == 0) throw new ServiceException("Add at least one photo.");
        if (files.Count > 6) throw new ServiceException("Add up to six photos of one garment. Use separate uploads for separate garments.");
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 100) throw new ServiceException("A request id is required.");

        // A retried upload returns the garment the first attempt created.
        var prior = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.OwnerId == current.Id && j.RequestId == requestId, ct);
        if (prior?.GarmentId is { } priorId)
        {
            return (await FindAsync(priorId), true);
        }

        await EnforceLimitsAsync(ct);

        var garment = new Garment
        {
            OwnerId = current.Id,
            Name = name?.Trim() ?? "",
            Category = string.IsNullOrWhiteSpace(category) ? "unknown" : Categories.Normalize(category),
            Status = GarmentStatus.Draft,
        };
        if (!string.IsNullOrWhiteSpace(name)) garment.ConfirmedFields.Add("name");
        if (!string.IsNullOrWhiteSpace(category)) garment.ConfirmedFields.Add("category");
        var linkEvidence = IntakeHints.ApplyToDraft(garment, hint);
        extras?.ApplyTo(garment);

        // Blobs are written before the rows that point at them. If the rows never land, the blobs go too.
        var stored = new List<MediaAsset>();
        var job = new Job { OwnerId = current.Id, Kind = "intake", GarmentId = garment.Id, RequestId = requestId };
        PhotoRevision? handedIn = null;
        try
        {
            var first = true;
            foreach (var file in files)
            {
                var asset = await StoreAsync(file.Content, first ? "original" : "view", garment.Id, ct, file.View ?? (first ? "front" : null));
                stored.Add(asset);
                if (first)
                {
                    garment.OriginalAssetId = asset.Id;
                    garment.DisplayAssetId = asset.Id;
                    garment.ContentHash = asset.Sha256;
                    // One photo can show several pieces, like two colors of the same shorts. A piece named or
                    // colored differently from the one with the same photo is another piece, not a duplicate.
                    var sameHash = await db.Garments.AsNoTracking()
                        .Where(x => x.ContentHash == asset.Sha256 && x.Status != GarmentStatus.Archived)
                        .Select(x => new { x.Id, x.Name, x.Color }).ToListAsync(ct);
                    garment.PossibleDuplicateOfId = sameHash.FirstOrDefault(x => !Listings.DifferentColors(garment.Color, x.Color)
                        && !(garment.Name.Length > 0 && x.Name.Length > 0 && Listings.DifferentColors(garment.Name, x.Name)))?.Id;
                }
                first = false;
            }

            // Checking a handed-in photo takes the AI, so with it off or paused the piece goes through the usual intake.
            if (extras?.CatalogPhoto is { } open && options.Value.OptionalProcessingEnabled
                && !await db.StyleProfiles.AsNoTracking().Select(p => p.AiOptOut).FirstOrDefaultAsync(ct))
            {
                await using var content = await open(ct);
                var asset = await StoreAsync(content, CatalogSubmission.AssetKind, garment.Id, ct);
                stored.Add(asset);
                handedIn = CatalogSubmission.ForIntake(garment, asset.Id, job.Id);
            }

            db.Garments.Add(garment);
            if (linkEvidence is not null) db.Evidence.Add(linkEvidence);
            db.Jobs.Add(job);
            if (handedIn is not null) db.Revisions.Add(handedIn);
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // Two identical requests raced. The unique request id kept the first one, with its own photos.
            db.ChangeTracker.Clear();
            await DiscardBlobsAsync(stored);
            var winner = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.OwnerId == current.Id && j.RequestId == requestId, CancellationToken.None);
            if (winner?.GarmentId is null) throw;
            return (await FindAsync(winner.GarmentId.Value), true);
        }
        catch
        {
            await DiscardBlobsAsync(stored);
            throw;
        }

        await EnqueueAsync(job);
        logger.LogInformation("Created garment draft {GarmentId} with job {JobId}", garment.Id, job.Id);
        return (garment, false);
    }

    // Labels ChatGPT already read from the photos, and a catalog photo it already drew. With these the intake job skips
    // the labeling model (see LabelAi.AlreadyLabeled) and checks the handed-in photo instead of making one.
    public sealed record IntakeExtras(string? Pattern = null, string? Brand = null, string? Fabric = null,
        Func<CancellationToken, Task<Stream>>? CatalogPhoto = null)
    {
        internal void Validate()
        {
            if (Pattern?.Trim().Length > 40) throw new ServiceException("Keep the pattern under 40 characters.");
            if (Brand?.Trim().Length > 100) throw new ServiceException("Keep the brand under 100 characters.");
            if (Fabric?.Trim().Length > 100) throw new ServiceException("Keep the fabric under 100 characters.");
        }

        internal void ApplyTo(Garment g)
        {
            Confirm(g, "pattern", Pattern?.Trim().ToLowerInvariant(), v => g.Pattern = v);
            Confirm(g, "brand", Brand?.Trim(), v => g.Brand = v);
            Confirm(g, "fabric", Fabric?.Trim().ToLowerInvariant(), v => g.Fabric = v);
        }

        private static void Confirm(Garment g, string field, string? value, Action<string> set)
        {
            if (string.IsNullOrWhiteSpace(value) || g.ConfirmedFields.Contains(field)) return;
            set(value);
            g.ConfirmedFields.Add(field);
        }
    }

    // What the person said about a new piece. Too-long text is refused rather than cut, so nothing they wrote is lost quietly.
    internal static IntakeHint ReadIntakeHint(string? details, string? link, string? size, string? color = null)
    {
        if (details is { Length: > IntakeHints.MaxDetails }) throw new ServiceException($"Keep the details under {IntakeHints.MaxDetails} characters.");
        if (!string.IsNullOrWhiteSpace(link) && (link.Trim().Length > IntakeHints.MaxLink || !SafeFetch.IsWebUrl(link.Trim(), out _)))
            throw new ServiceException("Paste a full product link starting with https://.");
        if (size is { Length: > IntakeHints.MaxSize }) throw new ServiceException($"Sizes are up to {IntakeHints.MaxSize} characters.");
        if (color?.Trim().Length > IntakeHints.MaxColor) throw new ServiceException($"Keep the color under {IntakeHints.MaxColor} characters.");
        return IntakeHints.Parse(details, link, size, color);
    }

    // The worker reads tag photos only with a model configured and when the owner hasn't turned AI off.
    private async Task<bool> CanReadTagsAsync() =>
        config is not null && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:Endpoint"])
        && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:Key"]) && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:Model"])
        && !await db.StyleProfiles.AsNoTracking().Select(p => p.AiOptOut).FirstOrDefaultAsync();

    // Best effort: a blob that can't be deleted now is only wasted space, never a broken garment.
    internal async Task DiscardBlobsAsync(IEnumerable<MediaAsset> assets)
    {
        foreach (var asset in assets)
        {
            if (db.Entry(asset).State == EntityState.Added) db.Entry(asset).State = EntityState.Detached;
            try { await media.DeleteAsync(asset.BlobName); }
            catch (Exception ex) { logger.LogWarning(ex, "Couldn't delete unused blob {Blob}", asset.BlobName); }
        }
    }

    internal const string StorageFull = StorageLimit.Full;

    // Recently deleted portraits still take up storage until they're purged, so they count.
    private async Task<long> StoredBytesAsync(CancellationToken ct) =>
        await db.Media.IgnoreQueryFilters([QueryFilters.Deleted]).SumAsync(m => (long?)m.Size, ct) ?? 0;

    // Media the person can see: not a photo of a deleted garment, nor a preview made from a deleted portrait.
    internal static IQueryable<MediaAsset> VisibleMedia(CloakroomDb db) => db.Media.Where(m =>
        (m.GarmentId == null || db.Garments.Any(g => g.Id == m.GarmentId))
        && !db.Visualizations.Any(v => v.ResultAssetId == m.Id && !db.Media.Any(p => p.Id == v.PortraitAssetId)));

    internal async Task EnforceLimitsAsync(CancellationToken ct)
    {
        var used = await StoredBytesAsync(ct);
        if (used > options.Value.StorageQuotaBytes) throw new ServiceException(StorageFull, 413);
        var queued = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running, ct);
        if (queued >= options.Value.MaxQueuedJobsPerAccount) throw new ServiceException("Lots of photos are still processing. Try again in a few minutes.", 429);
    }

    internal async Task EnqueueAsync(Job job)
    {
        try
        {
            await queue.EnqueueAsync(job);
        }
        catch (Exception ex)
        {
            // The job row stays queued, so Retry on the garment page can send it again.
            logger.LogWarning(ex, "Couldn't enqueue job {JobId}", job.Id);
        }
    }

    // Every stored upload counts against the account's storage, including ones this request added but hasn't saved yet.
    internal async Task<long> RoomLeftAsync(CancellationToken ct)
    {
        var used = await StoredBytesAsync(ct);
        var pending = db.ChangeTracker.Entries<MediaAsset>().Where(e => e.State == EntityState.Added).Sum(e => e.Entity.Size);
        return options.Value.StorageQuotaBytes - used - pending;
    }

    public async Task<MediaAsset> StoreAsync(Stream content, string kind, Guid? garmentId, CancellationToken ct, string? view = null)
    {
        using var buffer = new MemoryStream();
        await content.CopyToAsync(buffer, ct);
        if (buffer.Length == 0) throw new ServiceException("That file is empty.");
        if (buffer.Length > options.Value.MaxUploadBytes) throw new ServiceException($"Photos must be under {options.Value.MaxUploadBytes / 1024 / 1024} MB.", 413);
        var type = ImageSniffer.Detect(buffer.GetBuffer().AsSpan(0, (int)Math.Min(buffer.Length, 64)));
        // Photo processing can't decode HEIC, so it's turned away here instead of failing later.
        if (type == "image/heic") throw new ServiceException(ImageSniffer.HeicAdvice, 415);
        if (type is null) throw new ServiceException("Use a JPEG, PNG, WebP or GIF photo.", 415);
        if (buffer.Length > await RoomLeftAsync(ct)) throw new ServiceException(StorageFull, 413);

        // The hash is of the photo as taken, so a re-upload of the same file is still caught as a duplicate.
        var sha = Convert.ToHexString(SHA256.HashData(buffer.GetBuffer().AsSpan(0, (int)buffer.Length)));
        var stored = PhotoMetadata.Strip(buffer.ToArray(), type);
        var blob = await media.UploadAsync(current.Id, kind, new MemoryStream(stored), type, ct);
        var asset = new MediaAsset { OwnerId = current.Id, GarmentId = garmentId, Kind = kind, BlobName = blob, ContentType = type, Size = stored.Length, Sha256 = sha, View = view };
        db.Media.Add(asset);
        return asset;
    }

    public async Task<Garment> AddViewAsync(Guid id, UploadFile file, CancellationToken ct)
    {
        var g = await FindAsync(id);
        var asset = await StoreAsync(file.Content, "view", g.Id, ct, file.View ?? "detail");
        g.UpdatedAt = DateTimeOffset.UtcNow;
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            await DiscardBlobsAsync([asset]);
            throw;
        }
        return g;
    }

    // Makes one of a piece's extra photos its main photo. For pieces whose main photo was a generated image and the
    // person's own photo went in as a detail: the real photo becomes the original, and the generated one is checked as a
    // catalog photo, like one ChatGPT hands in, and applied only if it passes. Nothing new is generated here.
    // viewId picks the photo; without it, the piece's earliest extra photo is used.
    public async Task<(Garment Garment, bool Changed)> PromoteViewAsync(Guid id, Guid? viewId, bool previousIsGenerated, CancellationToken ct = default)
    {
        var g = await FindAsync(id);
        // A repeat changes nothing: the same photo is already the main one, or (for a generated main photo, where the
        // fix is one-off) the piece was fixed before. Otherwise a retry would promote the next extra photo too.
        if (viewId is { } same && same == g.OriginalAssetId) return (g, false);
        var oneOff = $"promote-{id:N}";
        if (previousIsGenerated && await db.Jobs.AsNoTracking().AnyAsync(j => j.OwnerId == current.Id && j.RequestId == oneOff, ct))
            return (g, false);
        var views = await db.Media.Where(m => m.GarmentId == id && m.Kind == "view").OrderBy(m => m.CreatedAt).ToListAsync(ct);
        var view = viewId is { } wanted ? views.FirstOrDefault(m => m.Id == wanted) : views.FirstOrDefault();
        var requestId = previousIsGenerated ? oneOff : $"promote-{id:N}-{Guid.CreateVersion7():N}";
        if (view is null) throw new ServiceException(viewId is null ? "This piece has no other photo to use." : "That photo isn't one of this piece's extra photos.", 404);
        if (!MediaPolicy.IsWebImage(view.ContentType)) throw new ServiceException("That photo can't be shown in a browser, so it can't be the main photo.", 409);

        var previous = g.OriginalAssetId is { } oldId ? await db.Media.FirstOrDefaultAsync(m => m.Id == oldId, ct) : null;
        view.Kind = "original";
        view.View = "front";
        g.OriginalAssetId = view.Id;
        // The old original's thumbnail stops being the piece's picture; the worker makes one of the new photo.
        foreach (var thumb in await db.Media.Where(m => m.GarmentId == id && m.Kind == "thumbnail" && m.View == "original").ToListAsync(ct))
            thumb.View = PromotedThumbnail;

        var job = new Job { OwnerId = current.Id, Kind = "promote", GarmentId = id, RequestId = requestId };
        if (previous is not null)
        {
            if (previousIsGenerated && options.Value.OptionalProcessingEnabled)
            {
                previous.Kind = CatalogSubmission.AssetKind;
                previous.View = null;
                var number = (await db.Revisions.Where(r => r.GarmentId == id).MaxAsync(r => (int?)r.Number, ct) ?? 0) + 1;
                var check = CatalogSubmission.ForIntake(g, previous.Id, job.Id);
                check.Number = number;
                db.Revisions.Add(check);
            }
            else
            {
                previous.Kind = "view";
                previous.View = "other";
            }
        }
        db.Jobs.Add(job);
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await GarmentDisplay.ApplyAsync(db, g, ct);
        await db.SaveChangesAsync(ct);
        await EnqueueAsync(job);
        return (g, true);
    }

    public const string PromotedThumbnail = "replaced-original";

    public async Task<Garment> UpdateAsync(Guid id, GarmentPatch patch)
    {
        var g = await FindAsync(id);
        if (patch.ExpectedVersion is int v && v != g.Version)
            throw new ServiceException("This garment changed somewhere else. Reload to see the current version.", 409);

        if (GarmentLimits.Check(patch) is { } tooLong) throw new ServiceException(tooLong);

        void Set(string field, Action apply, bool provided)
        {
            if (!provided) return;
            apply();
            if (!g.ConfirmedFields.Contains(field)) g.ConfirmedFields.Add(field);
            g.Suggestions.RemoveAll(s => s.Field == field);
            AutoLabels.Confirmed(g, field);
        }

        var before = (g.Brand, g.Name, g.Category, g.Color);
        Set("name", () => g.Name = patch.Name!.Trim(), patch.Name is not null);
        Set("category", () => g.Category = Categories.Normalize(patch.Category), patch.Category is not null);
        Set("color", () => g.Color = Clean(patch.Color), patch.Color is not null);
        Set("pattern", () => g.Pattern = Clean(patch.Pattern), patch.Pattern is not null);
        Set("formality", () => g.Formality = Clean(patch.Formality), patch.Formality is not null);
        Set("seasons", () => g.Seasons = Normalize(patch.Seasons!), patch.Seasons is not null);
        Set("occasions", () => g.Occasions = Normalize(patch.Occasions!), patch.Occasions is not null);
        Set("brand", () => g.Brand = Clean(patch.Brand), patch.Brand is not null);
        Set("fabric", () => g.Fabric = Clean(patch.Fabric), patch.Fabric is not null);
        Set("size", () => g.Size = Clean(patch.Size), patch.Size is not null);
        Set("styleCode", () => g.StyleCode = Clean(patch.StyleCode), patch.StyleCode is not null);
        if (patch.Notes is not null) g.Notes = Clean(patch.Notes);
        if (patch.Fit is not null)
        {
            if (patch.Fit is not ("" or "good" or "small" or "large")) throw new ServiceException("Fit is good, small or large.");
            g.Fit = patch.Fit.Length == 0 ? null : patch.Fit;
        }
        if (patch.FitNotes is not null) g.FitNotes = Clean(patch.FitNotes);
        if (patch.Measurements is not null) g.Measurements = GarmentMeasures.Replace(g.Measurements, patch.Measurements.OfType<Measurement>());
        if (patch.Presentation is "flat" or "shaped") g.Presentation = patch.Presentation;
        g.UpdatedAt = DateTimeOffset.UtcNow;
        // New details are worth another look for the shop listing, unless one is already found or on its way.
        var listingJob = before != (g.Brand, g.Name, g.Category, g.Color) && g.ListingStatus is not ("found" or "searching")
            ? await QueueListingAsync(g) : null;
        await SaveAsync();
        if (listingJob is not null) await EnqueueAsync(listingJob);
        return g;
    }

    public async Task<Garment> AcceptSuggestionsAsync(Guid id, List<string> fields)
    {
        var g = await FindAsync(id);
        foreach (var s in g.Suggestions.Where(s => fields.Contains(s.Field)).ToList())
        {
            Apply(g, s.Field, s.Value);
            if (!g.ConfirmedFields.Contains(s.Field)) g.ConfirmedFields.Add(s.Field);
            AutoLabels.Confirmed(g, s.Field);
            g.Suggestions.Remove(s);
        }
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return g;
    }

    public static void Apply(Garment g, string field, string value) => AutoLabels.Set(g, field, value);

    // Puts back what was filled in automatically. Null fields undoes all of it.
    public async Task<Garment> UndoAutoFillAsync(Guid id, List<string>? fields)
    {
        var g = await FindAsync(id);
        if (AutoLabels.Undo(g, fields is { Count: > 0 } ? fields : null).Count > 0) g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return g;
    }

    private static string? Clean(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    private static List<string> Normalize(List<string> values) =>
        values.Select(v => v.Trim().ToLowerInvariant()).Where(v => v.Length > 0).Distinct().ToList();

    // How many redraws run on the main queue at once; more than that are a batch and wait in the background.
    public const int RedrawsUpFront = 2;

    public async Task<PhotoRevision> RequestRevisionAsync(Guid id, string? instruction, string? presentation, string requestId)
    {
        if (!options.Value.OptionalProcessingEnabled) throw new ServiceException("Photo processing is paused right now. You can keep the original.", 503);
        var g = await FindAsync(id);
        if (g.OriginalAssetId is null && !await db.Media.AnyAsync(m => m.GarmentId == id && m.Kind == "listing"))
            throw new ServiceException("Catalog edits need a photo of the piece. Add one first.", 409);
        var prior = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.OwnerId == current.Id && j.RequestId == requestId);
        if (prior?.RevisionId is { } priorRevision)
            return await db.Revisions.FirstAsync(r => r.Id == priorRevision);

        await EnforceLimitsAsync(default);
        var chosenPresentation = presentation is "flat" or "shaped" ? presentation : g.Presentation;
        // A batch of redraws (ChatGPT asking for dozens at once) goes to the background queue, so a try-on isn't stuck behind it.
        var batch = await db.Jobs.CountAsync(j => j.Kind == "revise" && !j.Background && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)) >= RedrawsUpFront;
        // Two requests at once read the same highest number. The unique (garment, number) index turns the loser away,
        // so it reads the number again, or returns the winner when it was the same request sent twice.
        for (var attempt = 1; ; attempt++)
        {
            var number = (await db.Revisions.Where(r => r.GarmentId == id).MaxAsync(r => (int?)r.Number) ?? 0) + 1;
            var revision = new PhotoRevision
            {
                OwnerId = current.Id,
                GarmentId = id,
                Number = number,
                Instruction = (instruction ?? "").Trim(),
                Presentation = chosenPresentation,
            };
            var job = new Job { OwnerId = current.Id, Kind = "revise", GarmentId = id, RevisionId = revision.Id, RequestId = requestId, Background = batch };
            revision.JobId = job.Id;
            db.Revisions.Add(revision);
            db.Jobs.Add(job);
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                var winner = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.OwnerId == current.Id && j.RequestId == requestId);
                if (winner?.RevisionId is { } winnerRevision) return await db.Revisions.FirstAsync(r => r.Id == winnerRevision);
                if (attempt >= 3) throw new ServiceException("Another edit started at the same moment. Try again.", 409);
                continue;
            }
            await EnqueueAsync(job);
            return revision;
        }
    }

    // The decision is saved against the version the person was shown: revisionNumber is the revision they saw and
    // expectedVersion the garment's version then. Anything newer means they haven't seen the current version yet.
    public async Task<object> DecideRevisionAsync(Guid id, Guid revisionId, string decision, int? expectedVersion = null, int? revisionNumber = null)
    {
        var g = await FindAsync(id);
        var revision = await db.Revisions.FirstOrDefaultAsync(r => r.Id == revisionId && r.GarmentId == id)
            ?? throw new ServiceException("That photo version doesn't exist.", 404);
        if (decision is not ("approve" or "discard")) throw new ServiceException("Choose approve or discard.");
        if (revisionNumber is { } shown && shown != revision.Number)
            throw await RevisionConflictAsync(g, "This photo changed since you opened it. Reload to see the current one.");

        switch (decision)
        {
            case "approve":
                // A retry of an approval that already landed is a no-op, even though the approval itself moved the version on.
                if (revision.Status == RevisionStatus.Approved && g.ApprovedRevisionId == revision.Id)
                    return new { revision.Id, revision.Number, status = "approved", unchanged = true, version = g.Version };
                // An earlier version can be brought back, unless it's one of the old edits that kept the photo's background.
                var restoring = revision.Status == RevisionStatus.Superseded;
                if (restoring && (revision.AssetId is null || CatalogMethod.IsFramed(revision.Notes)))
                    throw new ServiceException("That version can't be used anymore. Choose Use original or redo the catalog photo.", 409);
                if (!restoring && revision.Status != RevisionStatus.Ready)
                    throw new ServiceException(revision.Status switch
                    {
                        RevisionStatus.Pending => "That version is still being made.",
                        RevisionStatus.Discarded => "That version was discarded.",
                        _ => "That version can't be approved.",
                    }, 409);
                // Photos that pass their checks are approved on their own, so an approved newer one doesn't block going back.
                if (!restoring && await db.Revisions.AnyAsync(r => r.GarmentId == id && r.Number > revision.Number && r.Status == RevisionStatus.Ready))
                    throw await RevisionConflictAsync(g, "A newer photo version is ready.");
                if (expectedVersion is { } version && version != g.Version)
                    throw await RevisionConflictAsync(g, "This garment changed somewhere else since you were shown it.");
                var previous = await db.Revisions.Where(r => r.GarmentId == id && r.Status == RevisionStatus.Approved).ToListAsync();
                foreach (var p in previous) p.Status = RevisionStatus.Superseded;
                revision.Status = RevisionStatus.Approved;
                revision.DecidedAt = DateTimeOffset.UtcNow;
                g.ApprovedRevisionId = revision.Id;
                g.UseOriginal = false;
                // Approving a catalog photo is choosing it, so it replaces a shop photo that was showing.
                g.ImageSource = "photo";
                await GarmentDisplay.ApplyAsync(db, g);
                break;
            case "discard":
                if (revision.Status == RevisionStatus.Approved) throw new ServiceException("Choose Use original to replace an approved photo.", 409);
                revision.Status = RevisionStatus.Discarded;
                revision.DecidedAt = DateTimeOffset.UtcNow;
                break;
        }

        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return new { revision.Id, revision.Number, status = revision.Status.ToString().ToLowerInvariant(), version = g.Version };
    }

    // A 409 that names the current revision and version, so the caller can show those before asking again.
    private async Task<ServiceException> RevisionConflictAsync(Garment g, string reason)
    {
        var current = await db.Revisions.AsNoTracking()
            .Where(r => r.GarmentId == g.Id && (r.Status == RevisionStatus.Ready || r.Status == RevisionStatus.Approved || r.Status == RevisionStatus.Pending))
            .OrderByDescending(r => r.Number).FirstOrDefaultAsync();
        var latest = current is null ? "There's no current photo version" : $"The current one is revision {current.Number} ({current.Status.ToString().ToLowerInvariant()}, id {current.Id})";
        return new ServiceException($"{reason} {latest}, and the garment is at version {g.Version}. Show the current version before deciding.", 409);
    }

    public async Task<Garment> UseOriginalAsync(Guid id)
    {
        var g = await FindAsync(id);
        var approved = await db.Revisions.Where(r => r.GarmentId == id && r.Status == RevisionStatus.Approved).ToListAsync();
        foreach (var r in approved) r.Status = RevisionStatus.Superseded;
        g.ApprovedRevisionId = null;
        g.UseOriginal = true;
        await GarmentDisplay.ApplyAsync(db, g);
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return g;
    }

    // Adds a listing lookup job unless one that hasn't started yet will do; that one reads the latest details when it
    // runs. A running lookup has already read the old ones, so a change (a picked result, a pasted link) gets a job of
    // its own, and the running one gives way when it can't save. The caller saves, then enqueues the returned job.
    // A web search job ("listing-web") only ever comes from the person asking for one.
    internal async Task<Job?> QueueListingAsync(Garment g, string? requestId = null, bool webSearch = false)
    {
        var waiting = await db.Jobs.Where(j => j.GarmentId == g.Id && (j.Kind == "listing" || j.Kind == "listing-web") && j.Status == JobStatus.Queued)
            .Select(j => j.Kind).ToListAsync();
        waiting.AddRange(db.ChangeTracker.Entries<Job>()
            .Where(e => e.State == EntityState.Added && e.Entity.GarmentId == g.Id && e.Entity.Kind.StartsWith("listing")).Select(e => e.Entity.Kind));
        if (waiting.Any(kind => kind == "listing-web" || !webSearch)) return null;
        var job = new Job
        {
            OwnerId = current.Id,
            Kind = webSearch ? "listing-web" : "listing",
            GarmentId = g.Id,
            RequestId = requestId ?? $"listing-{Guid.CreateVersion7():N}",
        };
        db.Jobs.Add(job);
        g.ListingStatus = "searching";
        g.ListingNote = webSearch ? "Searching the web for the shop listing." : "Looking for the shop listing.";
        return job;
    }

    public async Task<Garment> SaveToWardrobeAsync(Guid id)
    {
        var g = await FindAsync(id);
        if (string.IsNullOrWhiteSpace(g.Name)) g.Name = DefaultName(g);
        g.Status = GarmentStatus.Active;
        g.PossibleDuplicateOfId = null;
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return g;
    }

    public static string DefaultName(Garment g) => Naming.Default(g);

    public async Task<Garment> ResolveDuplicateAsync(Guid id, bool isDuplicate)
    {
        var g = await FindAsync(id);
        if (isDuplicate)
        {
            await DeleteAsync(id);
            return g;
        }
        g.PossibleDuplicateOfId = null;
        await DraftGate.SettleAsync(db, g);
        await SaveAsync();
        return g;
    }

    public async Task<Job> RetryAsync(Guid id)
    {
        var g = await FindAsync(id);
        // Only the photo's own processing. A shop search retries through "Find it again", and a paid web search only
        // ever runs when the person picks "Search the web for it".
        var job = await db.Jobs.Where(j => j.GarmentId == id && PhotoJobKinds.Contains(j.Kind) && j.Status != JobStatus.Succeeded)
            .OrderByDescending(j => j.CreatedAt).FirstOrDefaultAsync()
            ?? throw new ServiceException("Nothing is waiting to retry.");
        if (job.Status == JobStatus.Running && job.StartedAt > DateTimeOffset.UtcNow.AddMinutes(-5))
            throw new ServiceException("That job is still running.", 409);
        job.Status = JobStatus.Queued;
        job.Error = null;
        if (job.RevisionId is { } rid && await db.Revisions.FirstOrDefaultAsync(r => r.Id == rid) is { Status: RevisionStatus.Failed } rev)
        {
            rev.Status = RevisionStatus.Pending;
            rev.Error = null;
        }
        await SaveAsync();
        await EnqueueAsync(job);
        return job;
    }

    // Retries every piece whose photo couldn't be processed, as many as the processing queue has room for.
    public async Task<object> RetryFailedAsync()
    {
        var failed = await FailedPhotoGarmentsAsync(db);
        var running = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running);
        var room = Math.Max(0, options.Value.MaxQueuedJobsPerAccount - running);
        var retried = 0;
        foreach (var id in failed.Take(room))
        {
            try { await RetryAsync(id); retried++; }
            catch (ServiceException) { }
        }
        return new { retried, remaining = failed.Count - retried };
    }

    public async Task SetArchivedAsync(Guid id, bool archived)
    {
        var g = await FindAsync(id);
        g.Status = archived ? GarmentStatus.Archived : GarmentStatus.Active;
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
    }

    // Stamped on the jobs a delete stops, so restoring the garment knows which ones to start again.
    internal const string DeletedJobError = "Garment deleted.";

    // Moves the garment to Recently deleted. Its photos, labels, revisions and evidence, and its place in looks, trips
    // and wear history, stay as they are until it's restored or purged (RecentlyDeletedService). Meanwhile the deleted
    // filter hides it, and those views skip it.
    public async Task DeleteAsync(Guid id)
    {
        var g = await FindAsync(id);
        g.DeletedAt = DateTimeOffset.UtcNow;
        g.DeletedById = current.Id;
        foreach (var job in await db.Jobs.Where(j => j.GarmentId == id && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)).ToListAsync())
        {
            job.Status = JobStatus.Failed;
            job.Error = DeletedJobError;
        }
        await SaveAsync();
    }

    // What removing pieces for good does to what used them: looks drop them, trip lines keep a readable label, and
    // wear history keeps its snapshot without the link. `removed` maps each piece to its name.
    internal static void Unlink(IReadOnlyDictionary<Guid, string> removed, IEnumerable<Outfit> outfits, IEnumerable<Trip> trips, IEnumerable<WearEvent> wears, bool touch = true)
    {
        foreach (var o in outfits)
        {
            if (o.Items.RemoveAll(i => removed.ContainsKey(i.GarmentId)) > 0 && touch) o.UpdatedAt = DateTimeOffset.UtcNow;
        }
        foreach (var e in trips.SelectMany(t => t.Entries).Where(e => e.GarmentId is { } gid && removed.ContainsKey(gid)))
        {
            e.Label = $"{removed[e.GarmentId!.Value]} (removed from wardrobe)";
            e.GarmentId = null;
        }
        foreach (var i in wears.SelectMany(w => w.Items).Where(i => i.GarmentId is { } gid && removed.ContainsKey(gid))) i.GarmentId = null;
    }

    public async Task<Evidence> AddEvidenceAsync(Guid id, string kind, string? url, string? notes, Stream? file, CancellationToken ct)
    {
        var g = await FindAsync(id);
        var evidence = new Evidence { OwnerId = current.Id, GarmentId = id, Kind = kind, Notes = notes?.Trim() };
        MediaAsset? stored = null;
        if (kind == "url")
        {
            if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                throw new ServiceException("Paste a full product link starting with https://");
            evidence.Url = uri.ToString();
            evidence.Retailer = uri.Host.Replace("www.", "");
            try
            {
                var page = await SafeFetch.FetchPageAsync(http, evidence.Url, ct);
                if (page is not null)
                {
                    evidence.Title = page.Title;
                    evidence.Retailer = page.Site ?? evidence.Retailer;
                    evidence.Notes ??= page.Status == 200 ? "Page checked." : "The page didn't load. It may have been taken down.";
                }
            }
            catch (Exception ex)
            {
                logger.LogInformation("Product page fetch failed: {Message}", ex.Message);
                evidence.Notes ??= "Couldn't reach the page. The link is saved as given.";
            }
        }
        else if (kind is "receipt" or "tag" or "screenshot")
        {
            if (file is null) throw new ServiceException("Attach a photo or file.");
            stored = await StoreAsync(file, "evidence", id, ct, kind);
            evidence.AssetId = stored.Id;
        }
        else if (kind != "note")
        {
            throw new ServiceException("Unknown evidence type.");
        }

        Job? listingJob = null, labelJob = null;
        try
        {
            db.Evidence.Add(evidence);
            // A size written on a receipt or order note is purchase evidence. It's offered, never put over a size they confirmed.
            if (kind is "note" or "receipt" && IntakeHints.SizeFrom(evidence.Notes) is { } noted && !g.ConfirmedFields.Contains("size"))
            {
                evidence.Size = noted;
                AutoLabels.Apply(g, "size", noted, "purchase", 0.9);
            }
            g.MatchStatus = g.MatchStatus is "confirmed" ? g.MatchStatus : "possible";
            await RefreshQuestionAsync(g);
            // A link the person gave is the best lead for shop photos and labels. It also replaces a listing that was only
            // a guess, unless it's one of several the person still has to choose between.
            var betterLead = g.ListingStatus != "found"
                || g.MatchStatus != "confirmed" && g.PendingQuestion != Listings.ManyCandidatesQuestion
                    && Listings.NormalizeUrl(g.RetailerUrl) != Listings.NormalizeUrl(evidence.Url);
            if (kind == "url" && betterLead)
            {
                if (Listings.IsAskQuestion(g)) { g.PendingQuestion = null; g.PendingOptions = []; }
                listingJob = await QueueListingAsync(g);
            }
            // A tag photo is read for the size, brand and fabric when a model is configured and the owner allowed AI.
            if (kind == "tag" && await CanReadTagsAsync())
            {
                labelJob = new Job { OwnerId = current.Id, Kind = "label", GarmentId = id, RequestId = $"label-{Guid.CreateVersion7():N}" };
                db.Jobs.Add(labelJob);
            }
            g.UpdatedAt = DateTimeOffset.UtcNow;
            await SaveAsync();
        }
        catch
        {
            if (stored is not null) await DiscardBlobsAsync([stored]);
            throw;
        }
        if (listingJob is not null) await EnqueueAsync(listingJob);
        if (labelJob is not null) await EnqueueAsync(labelJob);
        return evidence;
    }

    // Two or more open candidates turn into a single "Which one is yours?" question.
    private async Task RefreshQuestionAsync(Garment g)
    {
        var candidates = await db.Evidence.Where(e => e.GarmentId == g.Id && e.Status == "candidate" && (e.Kind == "url" || e.Kind == "order")).ToListAsync();
        candidates.AddRange(db.ChangeTracker.Entries<Evidence>().Where(e => e.State == EntityState.Added && e.Entity.GarmentId == g.Id && e.Entity.Kind is "url" or "order").Select(e => e.Entity));
        candidates = candidates.DistinctBy(c => c.Id).ToList();
        if (g.MatchStatus != "confirmed" && candidates.Count >= 2)
        {
            g.PendingQuestion = Listings.ManyCandidatesQuestion;
            g.PendingOptions = candidates.Select(c => $"{c.Id}|{Listings.CandidateLabel(c)}").Append("none|Neither of these").ToList();
        }
    }

    public async Task<Garment> SelectMatchAsync(Guid id, Guid evidenceId)
    {
        var g = await FindAsync(id);
        var all = await db.Evidence.Where(e => e.GarmentId == id).ToListAsync();
        var chosen = all.FirstOrDefault(e => e.Id == evidenceId) ?? throw new ServiceException("That match doesn't exist.", 404);
        foreach (var e in all.Where(e => e.Kind is "url" or "order" && e.Id != evidenceId && e.Status == "candidate")) e.Status = "rejected";
        chosen.Status = "confirmed";
        g.MatchStatus = "confirmed";
        // An order line without a product link keeps whatever link the garment already has.
        var keepsLink = chosen.Kind == "order" && chosen.Url is null;
        var linkChanged = !keepsLink && Listings.NormalizeUrl(g.RetailerUrl) != Listings.NormalizeUrl(chosen.Url);
        if (!keepsLink)
        {
            g.RetailerUrl = chosen.Url;
            g.RetailerTitle = chosen.Title;
        }
        g.MatchReason = "Confirmed by you" + (chosen.Title is null ? "." : $": {chosen.Title}.");
        g.PendingQuestion = null;
        g.PendingOptions = [];
        foreach (var (field, value) in new[] { ("brand", chosen.Retailer), ("color", chosen.Color), ("size", chosen.Size), ("styleCode", chosen.Sku) })
        {
            if (value is null) continue;
            AutoLabels.Apply(g, field, value, "purchase", 0.9);
        }
        var listingJob = (chosen.Kind == "url" || chosen.Kind == "order" && chosen.Url is not null) && (g.ListingStatus != "found" || linkChanged) ? await QueueListingAsync(g) : null;
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await DraftGate.SettleAsync(db, g);
        await SaveAsync();
        await RemoveStaleCandidatePhotosAsync(id);
        if (listingJob is not null) await EnqueueAsync(listingJob);
        return g;
    }

    // "What size is it?" Their size is confirmed and a good fit counts as sizing evidence. "Not sure" stops the question.
    public async Task<Garment> AnswerSizeAsync(Guid id, string? size, string? fit, bool unsure)
    {
        var g = await FindAsync(id);
        try { SizeQuestions.Answer(g, size, fit, unsure); }
        catch (ArgumentException ex) { throw new ServiceException(ex.Message); }
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return g;
    }

    public async Task<Garment> AnswerQuestionAsync(Guid id, string answer)
    {
        var g = await FindAsync(id);
        if (g.PendingQuestion is null) throw new ServiceException("There's no open question on this garment.", 409);
        answer = (answer ?? "").Trim();
        if (answer.Length == 0) throw new ServiceException("Type an answer or pick one of the options.");
        var picked = answer.Split('|')[0];
        if (Guid.TryParse(picked, out var evidenceId)) return await SelectMatchAsync(id, evidenceId);
        var question = g.PendingQuestion;
        var listingQuestion = Listings.IsListingQuestion(question);
        Job? listingJob = null;

        // "link" and "tag" only tell the app to open the link box or the photo picker. The question stays open.
        if (picked is "link" or "tag" && Listings.IsAskQuestion(g)) return g;

        if (picked == "web")
        {
            if (!webIq.Value.Enabled) throw new ServiceException("Web search isn't set up here. Paste a link instead.", 409);
            if (string.IsNullOrWhiteSpace(g.Brand))
            {
                g.PendingQuestion = Listings.BrandQuestion;
                g.PendingOptions = [Listings.LinkOption, Listings.SkipOption];
                g.ListingStatus = "question";
                g.UpdatedAt = DateTimeOffset.UtcNow;
                await SaveAsync();
                return g;
            }
            g.PendingQuestion = null;
            g.PendingOptions = [];
            // Asking again is the person's choice, so an earlier empty search doesn't block it. The monthly cap still applies.
            g.WebSearchKey = null;
            listingJob = await QueueListingAsync(g, webSearch: true);
        }
        else if (picked is "none" or "skip")
        {
            await db.Evidence.Where(e => e.GarmentId == id && e.Status == "candidate").ExecuteUpdateAsync(s => s.SetProperty(e => e.Status, "rejected"));
            g.MatchStatus = picked == "skip" ? "skipped" : "unmatched";
            g.MatchReason = picked == "skip" ? "Identification skipped." : "None of the candidates matched.";
            g.PendingQuestion = null;
            g.PendingOptions = [];
            if (listingQuestion && g.ListingStatus != "found")
            {
                if (picked == "none")
                {
                    // None of the shop's results matched, so ask for something better to go on.
                    g.PendingQuestion = Listings.AskQuestion;
                    g.PendingOptions = Listings.AskOptions(webIq.Value.Enabled && !string.IsNullOrWhiteSpace(g.Brand));
                    g.ListingStatus = "question";
                    g.ListingNote = "None of those matched.";
                }
                else
                {
                    g.ListingStatus = "not-found";
                    g.ListingNote = "Not looked up.";
                }
            }
        }
        else if (SafeFetch.IsWebUrl(answer, out var link) && !answer.Contains(' '))
        {
            // A pasted link counts as the person's own pick.
            await ConfirmLinkAsync(g, link.ToString(), "From your link.");
            listingJob = await QueueListingAsync(g, webSearch: false);
        }
        else
        {
            db.Evidence.Add(new Evidence { OwnerId = current.Id, GarmentId = id, Kind = "note", Notes = answer, Status = "answer" });
            g.MatchReason = $"You said: {answer}";
            g.PendingQuestion = null;
            g.PendingOptions = [];
            if (question is Listings.AskQuestion or Listings.BrandQuestion && answer.Length <= 100)
            {
                // A brand gives the shop search something to go on. After "Search the web for it", the web search runs too.
                g.Brand = answer;
                if (!g.ConfirmedFields.Contains("brand")) g.ConfirmedFields.Add("brand");
                g.Suggestions.RemoveAll(s => s.Field == "brand");
                await ExpireSearchResultsAsync(g.Id);
                var webSearch = question == Listings.BrandQuestion;
                if (webSearch) g.WebSearchKey = null;
                listingJob = await QueueListingAsync(g, webSearch: webSearch);
            }
        }
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await DraftGate.SettleAsync(db, g);
        await SaveAsync();
        await RemoveStaleCandidatePhotosAsync(id);
        if (listingJob is not null) await EnqueueAsync(listingJob);
        return g;
    }

    // Search results' pictures go once the question is answered. The picked one stays until the listing lookup uses it.
    // Best effort: a leftover picture is only wasted space and goes with the garment.
    internal async Task RemoveStaleCandidatePhotosAsync(Guid garmentId)
    {
        try
        {
            var stale = await Listings.StaleCandidateMediaAsync(db, garmentId, CancellationToken.None);
            if (stale.Count == 0) return;
            db.Media.RemoveRange(stale);
            await db.SaveChangesAsync();
            await DiscardBlobsAsync(stale);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Couldn't remove old search result pictures for {GarmentId}", garmentId);
        }
    }

    // Saves a link the person gave as the confirmed match, replacing any open candidates.
    internal async Task<Evidence> ConfirmLinkAsync(Garment g, string url, string reason)
    {
        var all = await db.Evidence.Where(e => e.GarmentId == g.Id && e.Kind == "url").ToListAsync();
        var normalized = Listings.NormalizeUrl(url);
        foreach (var e in all.Where(e => e.Status is "candidate" or "confirmed" && Listings.NormalizeUrl(e.Url) != normalized)) e.Status = "rejected";
        var evidence = all.FirstOrDefault(e => Listings.NormalizeUrl(e.Url) == normalized);
        if (evidence is null)
        {
            evidence = new Evidence { OwnerId = current.Id, GarmentId = g.Id, Kind = "url", Url = url, Retailer = Listings.HostOf(url) };
            db.Evidence.Add(evidence);
        }
        evidence.Status = "confirmed";
        evidence.Notes = Listings.IsSearchResult(evidence) ? evidence.Notes : "Link you gave.";
        if (Listings.NormalizeUrl(g.RetailerUrl) != normalized) g.RetailerTitle = evidence.Title;
        g.MatchStatus = "confirmed";
        g.RetailerUrl = url;
        g.MatchReason = reason;
        if (Listings.IsListingQuestion(g.PendingQuestion)) { g.PendingQuestion = null; g.PendingOptions = []; }
        return evidence;
    }

    internal async Task ExpireSearchResultsAsync(Guid garmentId)
    {
        var old = await db.Evidence.Where(e => e.GarmentId == garmentId && e.Status == "candidate" && e.Notes != null && e.Notes.StartsWith(Listings.SearchNote)).ToListAsync();
        foreach (var e in old) e.Status = "expired";
    }

    public async Task<Garment> SkipIdentificationAsync(Guid id)
    {
        var g = await FindAsync(id);
        g.MatchStatus = "skipped";
        g.MatchReason = "Identification skipped.";
        g.PendingQuestion = null;
        g.PendingOptions = [];
        await SaveAsync();
        return g;
    }

    public static void Suggest(Garment g, string field, string value, string source, double confidence)
    {
        g.Suggestions.RemoveAll(s => s.Field == field);
        g.Suggestions.Add(new LabelSuggestion { Field = field, Value = value, Source = source, Confidence = confidence });
    }

    // Pieces that could stand in for this one: same slot, ranked by shared category, color, pattern and formality.
    public async Task<object> SimilarAsync(Guid id, int count = 3)
    {
        var g = await db.Garments.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id) ?? throw new ServiceException("Garment not found.", 404);
        var slot = Slots.ForCategory(g.Category);
        var pool = await db.Garments.AsNoTracking().Where(x => x.Id != id && x.Status == GarmentStatus.Active).ToListAsync();
        var ranked = pool.Where(x => Slots.ForCategory(x.Category) == slot)
            .Select(x => (Garment: x, Score: Similarity(g, x, out var why), Why: why))
            .OrderByDescending(t => t.Score).ThenByDescending(t => t.Garment.WearCount)
            .Take(Math.Clamp(count, 1, 6)).ToList();
        return new
        {
            garment = Summary(g),
            similar = ranked.Select(t => new { garment = Summary(t.Garment), why = t.Why }),
        };
    }

    internal static int Similarity(Garment a, Garment b, out List<string> why)
    {
        why = [];
        var score = 0;
        if (Categories.Same(a.Category, b.Category)) { score += 3; why.Add($"also a {Categories.Normalize(b.Category)}"); }
        if (Words(a.Color).Overlaps(Words(b.Color))) { score += 2; why.Add("same color family"); }
        else if (b.Color is not null) why.Add($"{b.Color} instead of {a.Color ?? "unknown color"}");
        if (a.Pattern is not null && a.Pattern == b.Pattern) { score += 2; why.Add(b.Pattern == "solid" ? "also solid" : $"also {b.Pattern}"); }
        else if (b.Pattern is not null) why.Add($"{b.Pattern} pattern");
        if (a.Formality is not null && a.Formality == b.Formality) { score += 1; why.Add($"just as {b.Formality}"); }
        if (a.Brand is not null && string.Equals(a.Brand, b.Brand, StringComparison.OrdinalIgnoreCase)) { score += 1; why.Add($"also {b.Brand}"); }
        return score;
    }

    private static HashSet<string> Words(string? value) =>
        (value ?? "").ToLowerInvariant().Split([' ', ',', '/', '-'], StringSplitOptions.RemoveEmptyEntries).ToHashSet();

    public async Task<object> CompareAsync(IReadOnlyList<Guid> ids)
    {
        if (ids.Count is < 2 or > 3) throw new ServiceException("Compare two or three garments.");
        var items = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id)).ToListAsync();
        if (items.Count != ids.Distinct().Count()) throw new ServiceException("Some of those garments aren't in your wardrobe.", 404);
        var ordered = ids.Select(id => items.First(i => i.Id == id)).ToList();
        string[] fields = ["color", "pattern", "category", "formality", "fabric", "brand", "seasons", "occasions", "wearCount"];
        return new
        {
            items = ordered.Select(g => new
            {
                g.Id, g.Name, g.Category, g.Color, g.Pattern, g.Formality, g.Fabric, g.Brand, g.Seasons, g.Occasions, g.WearCount, g.LastWornAt,
                image = g.DisplayAssetId is { } d ? links.Media(d) : null,
            }),
            differences = fields.Where(f => ordered.Select(g => Value(g, f)).Distinct().Count() > 1).ToList(),
        };

        static string Value(Garment g, string f) => f switch
        {
            "color" => g.Color ?? "", "pattern" => g.Pattern ?? "", "formality" => g.Formality ?? "", "fabric" => g.Fabric ?? "",
            "brand" => g.Brand ?? "", "seasons" => string.Join(',', g.Seasons), "occasions" => string.Join(',', g.Occasions),
            "category" => g.Category, "wearCount" => g.WearCount.ToString(System.Globalization.CultureInfo.InvariantCulture), _ => "",
        };
    }

    private async Task SaveAsync()
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ServiceException("This garment changed somewhere else. Reload to see the current version.", 409);
        }
    }

    public async Task WriteExportAsync(Stream output, CancellationToken ct)
    {
        using var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var account = await db.Accounts.AsNoTracking().FirstAsync(a => a.Id == current.Id, ct);
        var data = new ExportData
        {
            Version = 1,
            ExportedAt = DateTimeOffset.UtcNow,
            Account = new { account.Email, account.DisplayName, account.City },
            Garments = await db.Garments.AsNoTracking().ToListAsync(ct),
            Media = await VisibleMedia(db).AsNoTracking().ToListAsync(ct),
            Revisions = await db.Revisions.AsNoTracking().Where(r => db.Garments.Any(g => g.Id == r.GarmentId)).ToListAsync(ct),
            Evidence = await db.Evidence.AsNoTracking().Where(e => db.Garments.Any(g => g.Id == e.GarmentId)).ToListAsync(ct),
            Outfits = await db.Outfits.AsNoTracking().ToListAsync(ct),
            WearEvents = await db.WearEvents.AsNoTracking().ToListAsync(ct),
            Trips = await db.Trips.AsNoTracking().ToListAsync(ct),
            Profile = await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync(ct),
            Conversations = await db.Conversations.AsNoTracking().ToListAsync(ct),
            Sizes = await db.SizeEntries.AsNoTracking().ToListAsync(ct),
            Visualizations = await db.Visualizations.AsNoTracking().Where(v => db.Media.Any(p => p.Id == v.PortraitAssetId)).ToListAsync(ct),
            Dismissed = await db.Dismissed.AsNoTracking().ToListAsync(ct),
            GapDecisions = await db.GapDecisions.AsNoTracking().ToListAsync(ct),
            PackingLists = await db.PackingLists.AsNoTracking().Include(l => l.Items).ToListAsync(ct),
        };
        // Pieces in Recently deleted aren't exported, so what uses them reads as if they'd been removed for good.
        var deleted = await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AsNoTracking().Where(g => g.DeletedAt != null)
            .ToDictionaryAsync(g => g.Id, g => g.Name, ct);
        Unlink(deleted, data.Outfits, data.Trips, data.WearEvents, touch: false);
        foreach (var i in data.PackingLists.SelectMany(l => l.Items).Where(i => i.GarmentId is { } gid && deleted.ContainsKey(gid))) i.GarmentId = null;
        await using (var entry = zip.CreateEntry("cloakroom.json").Open())
        {
            await JsonSerializer.SerializeAsync(entry, data, ExportData.Json, ct);
        }
        foreach (var asset in data.Media)
        {
            await using var source = await media.OpenAsync(asset.BlobName, ct);
            await using var entry = zip.CreateEntry($"media/{asset.Id}", CompressionLevel.NoCompression).Open();
            await source.CopyToAsync(entry, ct);
        }
    }

    // Imports a Cloakroom export into the signed-in account with fresh ids, so one account's export
    // can never overwrite rows that belong to someone else.
    public async Task<object> ImportAsync(Stream zipStream, CancellationToken ct)
    {
        using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read);
        var manifest = zip.GetEntry("cloakroom.json") ?? throw new ServiceException("That isn't a Cloakroom export.");
        // The ZIP's own size claims can't be trusted, so the manifest is read with a hard cap instead of streamed into the parser.
        var json = await ReadBoundedAsync(manifest, MaxManifestBytes, ct) ?? throw new ServiceException("That export's list of garments is too big or empty to import.", 413);
        ExportData data;
        try { data = JsonSerializer.Deserialize<ExportData>(json, ExportData.Json) ?? throw new ServiceException("The export is empty."); }
        catch (JsonException) { throw new ServiceException("That export file is damaged."); }

        var ids = new Dictionary<Guid, Guid>();
        Guid Map(Guid old) => ids.TryGetValue(old, out var n) ? n : ids[old] = Guid.CreateVersion7();
        Guid? MapN(Guid? old) => old is { } o ? Map(o) : null;
        var imported = new HashSet<Guid>();
        Guid? MapAsset(Guid? old) => old is { } o && imported.Contains(o) ? Map(o) : null;
        var evidenceIds = data.Evidence.Select(e => e.Id).ToHashSet();
        var garmentIds = data.Garments.Select(g => g.Id).ToHashSet();
        // Thumbnails are keyed by the revision or shop photo they show, so those ids follow too.
        var viewIds = data.Revisions.Select(r => r.Id).Concat(data.Media.Select(m => m.Id)).ToHashSet();
        var heic = new HashSet<Guid>();
        var heicImported = new HashSet<Guid>();
        var previews = 0;

        var uploaded = new List<MediaAsset>();
        var listingJobs = new List<Job>();
        var skipped = 0;
        var room = await RoomLeftAsync(ct);
        try
        {
            foreach (var a in data.Media)
            {
                // The manifest's content type is just text in a zip, so the bytes decide, and only what an upload would accept gets in.
                var bytes = zip.GetEntry($"media/{a.Id}") is { } entry ? await ReadBoundedAsync(entry, options.Value.MaxUploadBytes, ct) : null;
                var type = bytes is null ? null : ImageSniffer.Detect(bytes.AsSpan(0, Math.Min(bytes.Length, 64)));
                // Older exports can hold HEIC originals from before HEIC was turned away. They're kept as the
                // original (served as MediaPolicy allows) but never shown as the garment's picture.
                var legacyHeic = type == "image/heic" && a.Kind is "original" or "view";
                if (type is null || !MediaPolicy.IsWebImage(type) && !legacyHeic)
                {
                    skipped++;
                    continue;
                }
                // The whole import is turned away rather than half-imported, and the photos it already stored go.
                if ((room -= bytes!.Length) < 0) throw new ServiceException(StorageLimit.ImportTooBig, 413);
                if (legacyHeic) { heic.Add(a.Id); heicImported.Add(Map(a.Id)); }
                bytes = PhotoMetadata.Strip(bytes!, type);
                var blob = await media.UploadAsync(current.Id, a.Kind, new MemoryStream(bytes), type, ct);
                var asset = new MediaAsset
                {
                    Id = Map(a.Id), OwnerId = current.Id, GarmentId = MapN(a.GarmentId), Kind = a.Kind, BlobName = blob, ContentType = type,
                    Size = bytes!.Length, Width = a.Width, Height = a.Height, Sha256 = Convert.ToHexString(SHA256.HashData(bytes)), CreatedAt = a.CreatedAt,
                    View = Guid.TryParse(a.View, out var viewOf) && viewIds.Contains(viewOf) ? Map(viewOf).ToString() : a.View,
                    SourceUrl = a.SourceUrl,
                };
                uploaded.Add(asset);
                imported.Add(a.Id);
                db.Media.Add(asset);
            }
            foreach (var g in data.Garments)
            {
                g.Id = Map(g.Id); g.OwnerId = current.Id; g.Version = 0;
                var oldDisplay = g.DisplayAssetId;
                g.OriginalAssetId = MapAsset(g.OriginalAssetId); g.DisplayAssetId = MapAsset(g.DisplayAssetId); g.ThumbnailAssetId = MapAsset(g.ThumbnailAssetId);
                g.ListingAssetId = MapAsset(g.ListingAssetId);
                if (g.ListingAssetId is null) g.ImageSource = "photo";
                g.ApprovedRevisionId = MapN(g.ApprovedRevisionId); g.PossibleDuplicateOfId = null;
                g.PendingOptions = RemapOptions(g.PendingOptions, old => evidenceIds.Contains(old) ? Map(old) : null);
                var choices = g.PendingOptions.Count(o => o.Contains('|') && Guid.TryParse(o[..o.IndexOf('|')], out _));
                var keepQuestion = g.PendingQuestion switch
                {
                    Listings.AskQuestion or Listings.BrandQuestion => true,
                    Listings.OneCandidateQuestion => choices >= 1,
                    _ => choices >= 2,
                };
                if (!keepQuestion)
                {
                    g.PendingQuestion = null;
                    g.PendingOptions = [];
                }
                // Nothing is running for the imported copy.
                if (g.ListingStatus == "searching" || g.ListingStatus == "question" && g.PendingQuestion is null) g.ListingStatus = "none";

                // A HEIC picture can't be shown, so fall back to a shop photo or the original's thumbnail.
                if (oldDisplay is { } od && heic.Contains(od)) g.DisplayAssetId = g.ImageSource == "listing" ? g.ListingAssetId : null;
                if (g.DisplayAssetId is null && g.ImageSource == "listing") g.DisplayAssetId = g.ListingAssetId;
                if (g.DisplayAssetId is null)
                {
                    if (g.OriginalAssetId is { } original && heicImported.Contains(original))
                        g.ListingNote = "This photo is HEIC, so it can't be shown. Add a JPEG or use the shop's photos.";
                    // Adam prefers shop photos anyway, so a garment with nothing to show gets a listing lookup.
                    if (g.ListingStatus is not ("found" or "question"))
                    {
                        var job = new Job { OwnerId = current.Id, Kind = "listing", GarmentId = g.Id, RequestId = $"import-listing-{g.Id:N}" };
                        listingJobs.Add(job);
                        db.Jobs.Add(job);
                        g.ListingStatus = "searching";
                    }
                }
                db.Garments.Add(g);
            }
            foreach (var r in data.Revisions)
            {
                r.Id = Map(r.Id); r.OwnerId = current.Id; r.GarmentId = Map(r.GarmentId); r.AssetId = MapAsset(r.AssetId); r.JobId = null;
                if (r.Status == RevisionStatus.Pending) r.Status = RevisionStatus.Failed;
                db.Revisions.Add(r);
            }
            foreach (var e in data.Evidence)
            {
                e.Id = Map(e.Id); e.OwnerId = current.Id; e.GarmentId = Map(e.GarmentId); e.AssetId = MapAsset(e.AssetId);
                db.Evidence.Add(e);
            }
            foreach (var o in data.Outfits)
            {
                o.Id = Map(o.Id); o.OwnerId = current.Id; o.Version = 0;
                foreach (var i in o.Items) i.GarmentId = Map(i.GarmentId);
                db.Outfits.Add(o);
            }
            foreach (var w in data.WearEvents)
            {
                w.Id = Map(w.Id); w.OwnerId = current.Id; w.OutfitId = MapN(w.OutfitId);
                foreach (var i in w.Items) i.GarmentId = MapN(i.GarmentId);
                db.WearEvents.Add(w);
            }
            foreach (var t in data.Trips)
            {
                t.Id = Map(t.Id); t.OwnerId = current.Id; t.Version = 0; t.RequestId = null;
                foreach (var e in t.Entries) { e.Id = Guid.CreateVersion7(); e.GarmentId = MapN(e.GarmentId); }
                db.Trips.Add(t);
            }
            foreach (var l in data.PackingLists)
            {
                l.Id = Map(l.Id); l.OwnerId = current.Id; l.Version = 0;
                foreach (var i in l.Items)
                {
                    // A piece that didn't come across leaves a plain label behind.
                    i.Id = Guid.CreateVersion7(); i.OwnerId = current.Id; i.PackingListId = l.Id; i.Version = 0;
                    i.GarmentId = i.GarmentId is { } old && garmentIds.Contains(old) ? Map(old) : null;
                }
                db.PackingLists.Add(l);
            }
            foreach (var e in data.Sizes)
            {
                e.Id = Guid.CreateVersion7(); e.OwnerId = current.Id;
                db.SizeEntries.Add(e);
            }
            foreach (var v in data.Visualizations)
            {
                // A preview without its portrait can't be shown or remade, so it stays behind.
                if (MapAsset(v.PortraitAssetId) is not { } portrait) continue;
                v.Id = Map(v.Id); v.OwnerId = current.Id; v.PortraitAssetId = portrait; v.ResultAssetId = MapAsset(v.ResultAssetId);
                v.GarmentIds = v.GarmentIds.Where(garmentIds.Contains).Select(Map).ToList();
                v.RequestId = $"import-{v.Id:N}";
                if (v.ResultAssetId is null && v.Status != "failed")
                {
                    v.Status = "failed";
                    v.Notes = "This preview didn't come across with the import. Make it again.";
                }
                db.Visualizations.Add(v);
                previews++;
            }
            // Saved cards are JSON holding garment, outfit, trip, preview and photo ids and links. Every id this import
            // gave a new one follows it; this runs after everything else is mapped so none is missed.
            foreach (var c in data.Conversations)
            {
                c.Id = Map(c.Id); c.OwnerId = current.Id;
                c.ContextGarmentIds = c.ContextGarmentIds.Where(garmentIds.Contains).Select(Map).ToList();
                foreach (var m in c.Messages) m.Cards = RemapIds(m.Cards, ids);
                db.Conversations.Add(c);
            }
            // Keys can hold garment ids, so those follow the garments to their new ids.
            string RemapKey(string key) => GuidPattern().Replace(key, m => Guid.TryParse(m.Value, out var old) && garmentIds.Contains(old) ? Map(old).ToString(m.Value.Contains('-') ? "D" : "N") : m.Value);
            var dismissed = (await db.Dismissed.Select(d => d.Key).ToListAsync(ct)).ToHashSet();
            foreach (var d in data.Dismissed)
            {
                var key = RemapKey(d.Key);
                if (!dismissed.Add(key)) continue;
                db.Dismissed.Add(new DismissedSuggestion { OwnerId = current.Id, Key = key, CreatedAt = d.CreatedAt });
            }
            var decided = (await db.GapDecisions.Select(d => d.Key).ToListAsync(ct)).ToHashSet();
            foreach (var d in data.GapDecisions)
            {
                var key = RemapKey(d.Key);
                if (!decided.Add(key)) continue;
                db.GapDecisions.Add(new GapDecision { OwnerId = current.Id, Key = key, Decision = d.Decision, UpdatedAt = d.UpdatedAt });
            }
            if (data.Profile is { } profile)
            {
                var mine = await db.StyleProfiles.FirstOrDefaultAsync(ct);
                if (mine is null) db.StyleProfiles.Add(mine = new StyleProfile { OwnerId = current.Id });
                MergeProfile(mine, profile);
            }
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            await DiscardBlobsAsync(uploaded);
            throw;
        }
        foreach (var job in listingJobs) await EnqueueAsync(job);
        return new
        {
            garments = data.Garments.Count, outfits = data.Outfits.Count, trips = data.Trips.Count, packingLists = data.PackingLists.Count, photos = uploaded.Count, skipped,
            previews, profile = data.Profile is not null,
        };
    }

    // Replaces every id in the text that the import mapped, keeping its format (with or without dashes, and its case).
    internal static string? RemapIds(string? text, IReadOnlyDictionary<Guid, Guid> ids) =>
        text is null ? null : GuidPattern().Replace(text, m =>
        {
            if (!Guid.TryParse(m.Value, out var old) || !ids.TryGetValue(old, out var mapped)) return m.Value;
            var s = mapped.ToString(m.Value.Contains('-') ? "D" : "N");
            return m.Value.Any(char.IsUpper) ? s.ToUpperInvariant() : s;
        });

    // Far beyond a household's wardrobe as JSON, but small enough that a crafted export can't use up the server's memory.
    internal const long MaxManifestBytes = 32L * 1024 * 1024;

    private static async Task<byte[]?> ReadBoundedAsync(ZipArchiveEntry entry, long max, CancellationToken ct)
    {
        if (entry.Length > max) return null;
        await using var source = entry.Open();
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + read > max) return null;
            buffer.Write(chunk, 0, read);
        }
        return buffer.Length == 0 ? null : buffer.ToArray();
    }

    // "{evidenceId}|title" options follow their evidence to its new id. Options for evidence that didn't come along are dropped.
    internal static List<string> RemapOptions(IEnumerable<string> options, Func<Guid, Guid?> map) =>
        options.Select(o =>
        {
            var bar = o.IndexOf('|');
            if (bar < 0 || !Guid.TryParse(o[..bar], out var old)) return o;
            return map(old) is { } id ? $"{id}{o[bar..]}" : null;
        }).OfType<string>().ToList();

    // An import adds to the signed-in account's profile and never replaces it. Consent switches stay as the account has them.
    internal static void MergeProfile(StyleProfile mine, StyleProfile from)
    {
        static List<string> Union(List<string> a, List<string> b) => a.Concat(b).Where(v => !string.IsNullOrWhiteSpace(v)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        mine.LikedColors = Union(mine.LikedColors, from.LikedColors);
        mine.AvoidedColors = Union(mine.AvoidedColors, from.AvoidedColors);
        mine.Palette = Union(mine.Palette, from.Palette);
        mine.Notes = Union(mine.Notes, from.Notes);
        mine.PaletteNotes ??= from.PaletteNotes;
        mine.Measurements = mine.Measurements
            .Concat(from.Measurements.Where(m => !mine.Measurements.Any(x => string.Equals(x.Name, m.Name, StringComparison.OrdinalIgnoreCase))))
            .ToList();
        mine.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public sealed class ExportData
    {
        public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true };
        public int Version { get; set; }
        public DateTimeOffset ExportedAt { get; set; }
        public object? Account { get; set; }
        public List<Garment> Garments { get; set; } = [];
        public List<MediaAsset> Media { get; set; } = [];
        public List<PhotoRevision> Revisions { get; set; } = [];
        public List<Evidence> Evidence { get; set; } = [];
        public List<Outfit> Outfits { get; set; } = [];
        public List<WearEvent> WearEvents { get; set; } = [];
        public List<Trip> Trips { get; set; } = [];
        public StyleProfile? Profile { get; set; }
        public List<Conversation> Conversations { get; set; } = [];
        public List<SizeEntry> Sizes { get; set; } = [];
        public List<Visualization> Visualizations { get; set; } = [];
        public List<DismissedSuggestion> Dismissed { get; set; } = [];
        public List<GapDecision> GapDecisions { get; set; } = [];
        public List<PackingList> PackingLists { get; set; } = [];
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}")]
    private static partial Regex GuidPattern();
}

public static class GarmentEndpoints
{
    // Photos in one new garment, at most. Each is checked against MaxUploadBytes in StoreAsync.
    internal const int MaxPhotosPerUpload = 6;

    // The server's default body limit (about 28 MiB) is below what the services allow, so upload endpoints set their own
    // instead of raising it for everything.
    private static RouteHandlerBuilder AllowBody(this RouteHandlerBuilder endpoint, long bytes) => endpoint
        .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(bytes))
        .WithFormOptions(multipartBodyLengthLimit: bytes);

    public static void MapGarmentEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        var limits = app.Services.GetRequiredService<IOptions<CloakroomOptions>>().Value;
        var onePhoto = limits.MaxUploadBytes + 1024 * 1024;

        api.MapGet("/garments", (string? status, string? category, string? q, string? color, string? occasion, string? missing, GarmentService s) =>
            s.ListAsync(status, category, q, color, occasion, missing));

        api.MapGet("/garments/{id:guid}", (Guid id, GarmentService s) => s.DetailAsync(id));

        api.MapPost("/garments", async (HttpRequest request, GarmentService s, CancellationToken ct) =>
        {
            if (!request.HasFormContentType) return Errors.Bad("Upload photos as a form.");
            var form = await request.ReadFormAsync(ct);
            var requestId = form["requestId"].ToString();
            var views = form["views"].ToArray();
            var files = form.Files.Select((f, i) => new UploadFile(f.OpenReadStream(), f.FileName, i < views.Length ? views[i] : null)).ToList();
            var (garment, existing) = await s.CreateDraftAsync(files, requestId, form["category"], form["name"], ct, form["details"], form["link"], form["size"], form["color"]);
            return Results.Ok(new { garment.Id, existing, review = s.Summary(garment) });
        }).DisableAntiforgery().AllowBody(MaxPhotosPerUpload * limits.MaxUploadBytes + 1024 * 1024);

        api.MapPost("/garments/{id:guid}/views", async (Guid id, HttpRequest request, GarmentService s, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.FirstOrDefault() ?? throw new ServiceException("Attach a photo.");
            await s.AddViewAsync(id, new UploadFile(file.OpenReadStream(), file.FileName, form["view"]), ct);
            return Results.Ok(await s.DetailAsync(id));
        }).DisableAntiforgery().AllowBody(onePhoto);

        api.MapPost("/garments/{id:guid}/views/{viewId:guid}/promote", async (Guid id, Guid viewId, PromoteInput? input, GarmentService s, CancellationToken ct) =>
        {
            await s.PromoteViewAsync(id, viewId, input?.PreviousIsGenerated ?? false, ct);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPatch("/garments/{id:guid}", async (Guid id, GarmentPatch patch, GarmentService s) =>
        {
            await s.UpdateAsync(id, patch);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/autofill/undo", async (Guid id, FieldList? req, GarmentService s) =>
        {
            await s.UndoAutoFillAsync(id, req?.Fields);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/suggestions/accept", async (Guid id, FieldList req, GarmentService s) =>
        {
            await s.AcceptSuggestionsAsync(id, req.Fields ?? []);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/revisions", async (Guid id, RevisionRequest req, GarmentService s) =>
        {
            var r = await s.RequestRevisionAsync(id, req.Instruction, req.Presentation, req.RequestId ?? Guid.NewGuid().ToString());
            return Results.Ok(new { r.Id, r.Number, status = r.Status.ToString().ToLowerInvariant() });
        });

        // version and number are the garment version and revision number the person was looking at.
        api.MapPost("/garments/{id:guid}/revisions/{revisionId:guid}/{decision}", (Guid id, Guid revisionId, string decision, int? version, int? number, GarmentService s) =>
            s.DecideRevisionAsync(id, revisionId, decision, version, number));

        api.MapPost("/garments/{id:guid}/use-original", async (Guid id, GarmentService s) =>
        {
            await s.UseOriginalAsync(id);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/save", async (Guid id, GarmentService s) =>
        {
            await s.SaveToWardrobeAsync(id);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/duplicate", async (Guid id, DuplicateDecision req, GarmentService s) =>
        {
            await s.ResolveDuplicateAsync(id, req.IsDuplicate);
            return req.IsDuplicate ? Results.NoContent() : Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/retry-failed", (GarmentService s) => s.RetryFailedAsync());

        api.MapPost("/garments/{id:guid}/retry", async (Guid id, GarmentService s) =>
        {
            var job = await s.RetryAsync(id);
            return Results.Ok(new { job.Id, status = job.Status.ToString().ToLowerInvariant() });
        });

        api.MapPost("/garments/{id:guid}/archive", async (Guid id, GarmentService s) => { await s.SetArchivedAsync(id, true); return Results.NoContent(); });
        api.MapPost("/garments/{id:guid}/restore", async (Guid id, GarmentService s) => { await s.SetArchivedAsync(id, false); return Results.NoContent(); });

        api.MapDelete("/garments/{id:guid}", async (Guid id, bool? confirm, GarmentService s) =>
        {
            if (confirm != true) return Errors.Bad("Confirm to move this garment to Recently deleted.");
            await s.DeleteAsync(id);
            return Results.NoContent();
        });

        api.MapPost("/garments/{id:guid}/evidence", async (Guid id, HttpRequest request, GarmentService s, CancellationToken ct) =>
        {
            string kind, url = "", notes = "";
            Stream? file = null;
            if (request.HasFormContentType)
            {
                var form = await request.ReadFormAsync(ct);
                kind = form["kind"].ToString();
                url = form["url"].ToString();
                notes = form["notes"].ToString();
                file = form.Files.FirstOrDefault()?.OpenReadStream();
            }
            else
            {
                var body = await request.ReadFromJsonAsync<EvidenceRequest>(ct) ?? new EvidenceRequest(null, null, null);
                kind = body.Kind ?? "url"; url = body.Url ?? ""; notes = body.Notes ?? "";
            }
            await s.AddEvidenceAsync(id, kind, url, notes, file, ct);
            return Results.Ok(await s.DetailAsync(id));
        }).DisableAntiforgery().AllowBody(onePhoto);

        api.MapPost("/garments/{id:guid}/match/{evidenceId:guid}", async (Guid id, Guid evidenceId, GarmentService s) =>
        {
            await s.SelectMatchAsync(id, evidenceId);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/size", async (Guid id, SizeAnswer req, GarmentService s) =>
        {
            await s.AnswerSizeAsync(id, req.Size, req.Fit, req.Unsure == true);
            return Results.Ok(await s.DetailAsync(id));
        });
        api.MapPost("/garments/{id:guid}/answer", async (Guid id, AnswerRequest req, GarmentService s) =>
        {
            await s.AnswerQuestionAsync(id, req.Answer ?? "");
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/skip-identification", async (Guid id, GarmentService s) =>
        {
            await s.SkipIdentificationAsync(id);
            return Results.Ok(await s.DetailAsync(id));
        });

        api.MapGet("/compare", (string ids, GarmentService s) =>
            s.CompareAsync(ids.Split(',').Select(Guid.Parse).ToList()));

        api.MapGet("/garments/{id:guid}/similar", (Guid id, int? count, GarmentService s) => s.SimilarAsync(id, count ?? 3));

        // Photos live at /media, outside /api, so a page full of them doesn't count against the edge's /api rate limit.
        // /api/media keeps working for links saved before the move.
        api.MapGet("/media/{id:guid}", MediaAsync);
        app.MapGet("/media/{id:guid}", MediaAsync).RequireAuthorization(Auth.Policy);

        api.MapGet("/jobs/{id:guid}", async (Guid id, CloakroomDb db, JobQueue queue, ILogger<JobQueue> logger) =>
        {
            if (await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == id) is not { } j) return Results.NotFound();
            await queue.ResendStrandedAsync([j], logger);
            return Results.Ok(new { j.Id, j.Kind, j.GarmentId, j.RevisionId, status = j.Status.ToString().ToLowerInvariant(), j.Error, j.Attempts, j.Stage, j.Progress, j.CreatedAt, j.StartedAt, j.CompletedAt });
        });

        api.MapGet("/export", async (HttpContext http, GarmentService s, CancellationToken ct) =>
        {
            http.Response.ContentType = "application/zip";
            http.Response.Headers.ContentDisposition = $"attachment; filename=\"cloakroom-{DateTime.UtcNow:yyyy-MM-dd}.zip\"";
            await using var buffer = new MemoryStream();
            await s.WriteExportAsync(buffer, ct);
            buffer.Position = 0;
            await buffer.CopyToAsync(http.Response.Body, ct);
        });

        api.MapPost("/import", async (HttpRequest request, GarmentService s, CancellationToken ct) =>
        {
            var form = await request.ReadFormAsync(ct);
            var file = form.Files.FirstOrDefault() ?? throw new ServiceException("Choose a Cloakroom export file.");
            // The form already buffered the upload (to disk when it's large), so it's read from there, not copied again.
            await using var stream = file.OpenReadStream();
            return Results.Ok(await s.ImportAsync(stream, ct));
        }).DisableAntiforgery().AllowBody(limits.MaxImportBytes);
    }

    private static async Task<IResult> MediaAsync(Guid id, CloakroomDb db, MediaStore media, ShareService shares, HttpContext http, CancellationToken ct)
    {
        var asset = await GarmentService.VisibleMedia(db).AsNoTracking().FirstOrDefaultAsync(m => m.Id == id, ct);
        var shared = asset is null;
        asset ??= await shares.SharedMediaAsync(id);
        if (asset is null) return Results.NotFound();
        // Each upload gets a new id and its blob is never rewritten, so your own photos can be kept for a year. One seen
        // through a share must disappear the moment the share is revoked, so it's never cached.
        http.Response.Headers.CacheControl = shared ? "no-store" : "private, max-age=31536000, immutable";
        // Stored types can come from an import, so only known images render inline. Everything else downloads.
        MediaPolicy.Apply(http.Response, asset.ContentType);
        return Results.Stream(await media.OpenAsync(asset.BlobName, ct), MediaPolicy.SafeContentType(asset.ContentType));
    }

    public sealed record FieldList(List<string>? Fields);
    public sealed record RevisionRequest(string? Instruction, string? Presentation, string? RequestId);
    public sealed record DuplicateDecision(bool IsDuplicate);
    public sealed record EvidenceRequest(string? Kind, string? Url, string? Notes);
    public sealed record AnswerRequest(string? Answer);
    public sealed record SizeAnswer(string? Size, string? Fit, bool? Unsure);
}
