using System.ComponentModel;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace Cloakroom.Api;

public sealed record CatalogRedoRequest(List<Guid>? Ids, string? RequestId);

// Makes new catalog photos for pieces already in the wardrobe, one at a time or in bulk. Each redo is an ordinary
// revision request. A photo that passes its checks becomes the piece's photo on its own; the one before stays in its history.
public sealed class CatalogRedoService(CloakroomDb db, GarmentService garments, AiBudget budget, IConfiguration config, IOptions<CloakroomOptions> options)
{
    public const string Instruction = CatalogPlan.RedoInstruction;
    // Each redo can take up to this many image calls (the first try and its retries).
    public const int ImagesPerPhoto = CatalogRun.MaxAttempts;
    private static readonly string[] Finished = [CatalogMethod.Generated, CatalogMethod.Shop];

    private bool ImageModelReady => !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageEndpoint"]) && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageKey"]);

    // Pieces with a photo to work from, that aren't archived and have no version being made right now.
    private IQueryable<Garment> Redoable() => db.Garments.Where(g => g.Status != GarmentStatus.Archived
        && (g.OriginalAssetId != null || db.Media.Any(m => m.GarmentId == g.Id && m.Kind == "listing"))
        && !db.Revisions.Any(r => r.GarmentId == g.Id && r.Status == RevisionStatus.Pending));

    // Pieces the bulk redo would pick up: those without an AI or shop catalog photo yet.
    private IQueryable<Garment> Outstanding() => Redoable()
        .Where(g => !db.Revisions.Any(r => r.GarmentId == g.Id && r.Method != null && Finished.Contains(r.Method)
            && (r.Status == RevisionStatus.Ready || r.Status == RevisionStatus.Approved)));

    public async Task<object> StatusAsync()
    {
        var month = await budget.ThisMonthAsync();
        return new
        {
            available = ImageModelReady && !await AiOptedOutAsync(),
            outstanding = await Outstanding().CountAsync(),
            imagesLeft = Math.Max(0, month.ImageLimit - month.Images),
        };
    }

    // ids: the pieces to redo. Without ids, every piece that doesn't have a new catalog photo yet, as many as this month's allowance covers.
    public async Task<object> RedoAsync(IReadOnlyCollection<Guid>? ids, string requestId)
    {
        if (!ImageModelReady) throw new ServiceException("AI photo editing isn't set up, so there's nothing better to make yet.", 409);
        if (await AiOptedOutAsync()) throw new ServiceException("AI is turned off in Settings. Turn it on to redo catalog photos.", 409);
        var month = await budget.ThisMonthAsync();
        var imagesLeft = Math.Max(0, month.ImageLimit - month.Images);
        if (imagesLeft < ImagesPerPhoto) throw new ServiceException(AiBudget.PausedMessage, 429);

        // Each piece's request id is built from this one, and request ids are capped at 100 characters.
        if (requestId.Length > 60) requestId = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(requestId)))[..32];
        var explicitIds = ids is { Count: > 0 };
        if (explicitIds && ids!.Count > 100) throw new ServiceException("Choose up to 100 pieces at a time.");
        var query = explicitIds ? Redoable().Where(g => ids!.Contains(g.Id)) : Outstanding();
        var picked = await query.OrderBy(g => g.CreatedAt).Select(g => g.Id).ToListAsync();
        var requested = explicitIds ? ids!.Distinct().Count() : picked.Count;

        var running = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running);
        var room = Math.Min(imagesLeft / ImagesPerPhoto, Math.Max(0, options.Value.MaxQueuedJobsPerAccount - running));
        var queued = new List<object>();
        foreach (var id in picked.Take(room))
        {
            var r = await garments.RequestRevisionAsync(id, Instruction, null, $"{requestId}:{id}");
            queued.Add(new { id, revisionId = r.Id, r.Number });
        }
        return new
        {
            queued = queued.Count,
            items = queued,
            skipped = requested - picked.Count,
            remaining = picked.Count - queued.Count,
            note = picked.Count > queued.Count
                ? "Some pieces are waiting: this month's AI allowance or the processing queue is full. Run it again later for the rest."
                : queued.Count == 0 ? "Nothing to redo: every piece already has a new catalog photo or one is being made." : null,
        };
    }

    // How a batch of redos is going, in one request: the bulk progress bar polls this, never one request per piece.
    public async Task<CatalogBatchStatus> BatchStatusAsync(IReadOnlyCollection<Guid> revisionIds)
    {
        if (revisionIds.Count > 100) throw new ServiceException("Ask about up to 100 photos at a time.");
        var ids = revisionIds.Distinct().ToList();
        var revisions = await db.Revisions.AsNoTracking().Where(r => ids.Contains(r.Id))
            .Select(r => new { r.Id, r.GarmentId, r.Status, r.Method, r.Error }).ToListAsync();
        var jobs = await db.Jobs.AsNoTracking().Where(j => j.RevisionId != null && ids.Contains(j.RevisionId.Value))
            .Select(j => new { j.RevisionId, j.Stage, j.Progress, j.CreatedAt }).ToListAsync();
        var items = revisions.Select(r =>
        {
            var job = jobs.Where(j => j.RevisionId == r.Id).OrderByDescending(j => j.CreatedAt).FirstOrDefault();
            return new CatalogBatchItem(r.GarmentId, r.Id, CatalogBatch.State(r.Status, r.Method), job?.Stage, job?.Progress, r.Error);
        }).ToList();
        return CatalogBatch.Summarize(ids.Count, items);
    }

    private Task<bool> AiOptedOutAsync() => db.StyleProfiles.AsNoTracking().Select(p => p.AiOptOut).FirstOrDefaultAsync();
}

public static class CatalogRedoEndpoints
{
    public static void MapCatalogRedoEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/garments").RequireAuthorization(Auth.Policy);
        api.MapGet("/catalog/redo", (CatalogRedoService s) => s.StatusAsync());
        api.MapPost("/catalog/redo", (CatalogRedoRequest? req, CatalogRedoService s) =>
            s.RedoAsync(req?.Ids, req?.RequestId ?? Guid.NewGuid().ToString()));
        // ?revisions=id,id,... — the revision ids a bulk redo returned.
        api.MapGet("/catalog/redo/status", (string? revisions, CatalogRedoService s) =>
            s.BatchStatusAsync(CatalogBatch.ParseIds(revisions)));
        api.MapPost("/{id:guid}/catalog/redo", (Guid id, CatalogRedoRequest? req, CatalogRedoService s) =>
            s.RedoAsync([id], req?.RequestId ?? Guid.NewGuid().ToString()));
    }
}

[McpServerToolType]
public sealed class CatalogTools(CatalogRedoService redo, LinkBuilder links)
{
    [McpServerTool(Name = "redo_catalog_photos", Title = "Redo catalog photos", Idempotent = true),
     Description("Makes new catalog photos for pieces already in the wardrobe, with the AI photo pipeline. A new photo that passes its checks becomes the piece's photo automatically, so there's nothing to approve; the previous photo and the original stay in its history, and Use original or an earlier version is one tap in the app. Photos that couldn't be made leave the current one in place. Each item's id is the garment id and its url opens that piece in the app. Pass ids for specific pieces, or none for every piece without a new catalog photo yet (as many as this month's AI allowance covers). Pass a request_id and reuse it on retries.")]
    public async Task<string> Redo(string request_id, Guid[]? ids = null) =>
        McpSetup.Items(await redo.RedoAsync(ids, $"mcp:{request_id}"), $"{links.BaseUrl}/#/review", links.Garment);
}

public sealed record CatalogBatchItem(Guid Id, Guid RevisionId, string State, string? Stage, int? Progress, string? Error);
public sealed record CatalogBatchStatus(int Total, int Done, int Failed, int Pending, List<CatalogBatchItem> Items);

public static class CatalogBatch
{
    // done: made (applied, or a cleanup waiting for a look). failed: couldn't be made. pending: still being made.
    public static string State(RevisionStatus status, string? method) => status switch
    {
        RevisionStatus.Pending => "pending",
        RevisionStatus.Failed => "failed",
        _ => "done",
    };

    public static CatalogBatchStatus Summarize(int asked, List<CatalogBatchItem> items)
    {
        var done = items.Count(i => i.State == "done");
        var failed = items.Count(i => i.State == "failed");
        // A revision that's gone (the piece was deleted) counts as finished, so the bar can still reach the end.
        return new CatalogBatchStatus(asked, done + (asked - items.Count), failed, items.Count(i => i.State == "pending"), items);
    }

    public static List<Guid> ParseIds(string? csv) =>
        (csv ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(v => Guid.TryParse(v, out var id) ? id : (Guid?)null).Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
}

// Brings existing pieces in line with photos and labels that apply themselves. Safe to run on every start:
// - an old framed edit that kept the photo's background is never a catalog photo, so the piece goes back to its original;
// - a passed catalog photo still waiting as a draft becomes the piece's photo;
// - labels waiting as suggestions fill in, except over fields the person set;
// - new pieces with nothing left for a person go to the wardrobe;
// - photos that failed because a service was busy go back in the queue, or get marked for a redo;
// - pieces without a catalog photo get one queued while this month's AI allowance has room, otherwise they're marked for a redo.
public static class CatalogBackfill
{
    public const int QueuePerStart = 40;
    // A piece whose backfill redo kept hitting a busy service is tried again on later starts, up to this many times in all.
    public const int MaxBackfillTries = 5;
    private static readonly string[] Finished = [CatalogMethod.Generated, CatalogMethod.Shop];
    public static string RequestId(Guid garmentId, int attempt = 1) => attempt <= 1 ? $"catalog-backfill:{garmentId}" : $"catalog-backfill:{garmentId}:{attempt}";

    public sealed record Result(int Unframed, int Approved, int Labeled, int Queued);

    public static async Task<Result> ApplyAsync(IServiceProvider services, CancellationToken ct = default)
    {
        var db = services.GetRequiredService<CloakroomDb>();
        var config = services.GetRequiredService<IConfiguration>();
        var options = services.GetRequiredService<IOptions<CloakroomOptions>>().Value;
        var owners = await db.Accounts.AsNoTracking().Select(a => a.Id).ToListAsync(ct);
        int unframed = 0, approved = 0, labeled = 0, queued = 0;
        var canQueue = options.OptionalProcessingEnabled
            && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageEndpoint"]) && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageKey"]);
        foreach (var owner in owners)
        {
            db.CurrentOwnerId = owner;
            var (u, a, l) = await FixAsync(db, ct);
            unframed += u; approved += a; labeled += l;
            db.ChangeTracker.Clear();
            if (canQueue) queued += await RecoverBusyAsync(db, services, options, ct);
            db.ChangeTracker.Clear();
            if (canQueue) queued += await QueueAsync(db, services, owner, options, ct);
            db.ChangeTracker.Clear();
            if (options.OptionalProcessingEnabled) queued += await QueueShopCutoutsAsync(db, services, options, ct);
            db.ChangeTracker.Clear();
        }
        return new Result(unframed, approved, labeled, queued);
    }

    public static async Task<(int Unframed, int Approved, int Labeled)> FixAsync(CloakroomDb db, CancellationToken ct = default)
    {
        var live = await db.Revisions.Where(r => r.Status == RevisionStatus.Approved || r.Status == RevisionStatus.Ready).ToListAsync(ct);
        var framed = live.Where(r => CatalogMethod.IsFramed(r.Notes)).ToList();
        var drafts = live.Where(r => r.Status == RevisionStatus.Ready && CatalogMethod.AutoApproves(r.Method) && r.AssetId is not null)
            .GroupBy(r => r.GarmentId).Select(g => g.OrderByDescending(r => r.Number).First()).ToList();
        var garmentIds = framed.Select(r => r.GarmentId).Concat(drafts.Select(r => r.GarmentId)).ToHashSet();
        var garments = await db.Garments.Where(g => g.Status != GarmentStatus.Archived).ToListAsync(ct);
        var byId = garments.ToDictionary(g => g.Id);
        int unframed = 0, approved = 0, labeled = 0;

        foreach (var r in framed)
        {
            r.Status = RevisionStatus.Superseded;
            if (!byId.TryGetValue(r.GarmentId, out var g)) continue;
            if (g.ApprovedRevisionId == r.Id) g.ApprovedRevisionId = null;
            g.CatalogNeeded = true;
            unframed++;
        }
        foreach (var r in drafts)
        {
            // Use original was the person's choice, so a draft made before or after it doesn't take over.
            if (!byId.TryGetValue(r.GarmentId, out var g) || g.UseOriginal || CatalogMethod.IsFramed(r.Notes)) continue;
            foreach (var p in live.Where(p => p.GarmentId == r.GarmentId && p.Id != r.Id && p.Status is RevisionStatus.Approved or RevisionStatus.Ready))
                p.Status = RevisionStatus.Superseded;
            r.Status = RevisionStatus.Approved;
            r.DecidedAt = DateTimeOffset.UtcNow;
            g.ApprovedRevisionId = r.Id;
            g.ImageSource = "photo";
            g.CatalogNeeded = false;
            approved++;
        }
        foreach (var g in garments)
        {
            if (AutoLabels.ApplyPending(g) > 0) { labeled++; garmentIds.Add(g.Id); }
        }
        foreach (var g in garments.Where(g => g.Status == GarmentStatus.Draft))
            await DraftGate.SettleAsync(db, g, null, ct);
        foreach (var id in garmentIds)
        {
            if (!byId.TryGetValue(id, out var g)) continue;
            await GarmentDisplay.ApplyAsync(db, g, ct);
            g.UpdatedAt = DateTimeOffset.UtcNow;
        }
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
        return (unframed, approved, labeled);
    }

    // Pieces that show a shop photo as it came get it cut out once, like any other catalog photo. No image model is used.
    public static async Task<List<Job>> PlanShopCutoutsAsync(CloakroomDb db, int room, CancellationToken ct = default)
    {
        var showing = await db.Garments
            .Where(g => g.ImageSource == "listing" && g.ListingAssetId != null && g.Status != GarmentStatus.Archived
                && !db.Revisions.Any(r => r.GarmentId == g.Id && r.SourceAssetId == g.ListingAssetId))
            .OrderBy(g => g.CreatedAt).Take(room).ToListAsync(ct);
        var jobs = new List<Job>();
        foreach (var g in showing)
            if (await ShopCutout.QueueAsync(db, g, ct) is { } job)
            {
                job.Background = true;
                jobs.Add(job);
            }
        return jobs;
    }

    private static async Task<int> QueueShopCutoutsAsync(CloakroomDb db, IServiceProvider services, CloakroomOptions options, CancellationToken ct)
    {
        var running = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running, ct);
        var room = Math.Min(QueuePerStart, Math.Max(0, options.MaxQueuedJobsPerAccount - running));
        if (room == 0) return 0;
        var jobs = await PlanShopCutoutsAsync(db, room, ct);
        if (jobs.Count == 0) return 0;
        await db.SaveChangesAsync(ct);
        var queue = services.GetRequiredService<JobQueue>();
        foreach (var job in jobs) try { await queue.EnqueueBackgroundAsync(job); } catch (Exception) { }
        return jobs.Count;
    }

    // Pieces whose newest photo job failed because a service was busy (the image service turning requests away, mostly).
    // A new piece's intake runs again, up to room of them. Any other piece without a catalog photo is marked for a redo,
    // which QueueAsync then queues within the allowance. Pieces that already have a catalog photo are left alone.
    public static async Task<List<Job>> PlanBusyRecoveryAsync(CloakroomDb db, int room, CancellationToken ct = default)
    {
        var busy = PhotoFailures.TransientErrors;
        var kinds = PhotoFailures.JobKinds;
        var candidates = await db.Jobs
            .Where(j => j.Status == JobStatus.Failed && j.GarmentId != null && kinds.Contains(j.Kind) && j.Error != null && busy.Contains(j.Error))
            .Select(j => j.GarmentId!.Value).Distinct().ToListAsync(ct);
        if (candidates.Count == 0) return [];
        var jobs = await db.Jobs.Where(j => j.GarmentId != null && candidates.Contains(j.GarmentId.Value) && kinds.Contains(j.Kind)).ToListAsync(ct);
        var latest = jobs.GroupBy(j => j.GarmentId!.Value).Select(g => g.MaxBy(j => j.CreatedAt)!)
            .Where(j => j.Status == JobStatus.Failed && PhotoFailures.IsTransientError(j.Error)).ToDictionary(j => j.GarmentId!.Value);
        var ids = latest.Keys.ToList();
        var garments = await db.Garments.Where(g => ids.Contains(g.Id) && g.Status != GarmentStatus.Archived).OrderBy(g => g.CreatedAt).ToListAsync(ct);
        var revisions = (await db.Revisions.Where(r => ids.Contains(r.GarmentId)).ToListAsync(ct)).ToLookup(r => r.GarmentId);
        var requeued = new List<Job>();
        foreach (var g in garments)
        {
            var job = latest[g.Id];
            // Labels and the first photo come from intake, so a new piece that never got through it runs it again.
            if (job.Kind == "intake" && g.Status == GarmentStatus.Draft)
            {
                if (requeued.Count >= room) continue;
                job.Status = JobStatus.Queued;
                job.Attempts = 0;
                job.Background = true;
                job.CreatedAt = DateTimeOffset.UtcNow;
                job.Error = null;
                job.StartedAt = null;
                job.CompletedAt = null;
                job.Stage = null;
                job.Progress = 0;
                requeued.Add(job);
                continue;
            }
            // The failure is settled either way, so it no longer reads as "couldn't be processed".
            job.Error = PhotoFailures.Busy;
            if (job.RevisionId is { } rid && revisions[g.Id].FirstOrDefault(r => r.Id == rid) is { Status: RevisionStatus.Failed } failed) failed.Error = PhotoFailures.Busy;
            if (CatalogProgress.Of(g, revisions[g.Id], intakeRunning: false) == CatalogPhotoState.Needed) g.CatalogNeeded = true;
        }
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
        return requeued;
    }

    private static async Task<int> RecoverBusyAsync(CloakroomDb db, IServiceProvider services, CloakroomOptions options, CancellationToken ct)
    {
        var budget = services.GetRequiredService<AiBudget>();
        var month = await budget.ThisMonthAsync(ct);
        var running = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running, ct);
        var room = Math.Min(QueuePerStart, Math.Min(Math.Max(0, month.ImageLimit - month.Images) / CatalogRun.MaxAttempts, Math.Max(0, options.MaxQueuedJobsPerAccount - running)));
        var jobs = await PlanBusyRecoveryAsync(db, room, ct);
        if (jobs.Count == 0) return 0;
        var queue = services.GetRequiredService<JobQueue>();
        foreach (var job in jobs) try { await queue.EnqueueBackgroundAsync(job); } catch (Exception) { }
        return jobs.Count;
    }

    // Queues a catalog redo for pieces marked as needing one, within the AI allowance and the queue limit. Each piece gets
    // one try, and more only while the earlier ones failed because a service was busy.
    private static async Task<int> QueueAsync(CloakroomDb db, IServiceProvider services, Guid owner, CloakroomOptions options, CancellationToken ct)
    {
        if (await db.StyleProfiles.AsNoTracking().Select(p => p.AiOptOut).FirstOrDefaultAsync(ct)) return 0;
        var needed = await db.Garments.AsNoTracking()
            .Where(g => g.CatalogNeeded && g.Status != GarmentStatus.Archived && g.OriginalAssetId != null && !g.UseOriginal
                && !db.Revisions.Any(r => r.GarmentId == g.Id && r.Status == RevisionStatus.Pending)
                && !db.Revisions.Any(r => r.Id == g.ApprovedRevisionId && r.Status == RevisionStatus.Approved && r.Method != null && Finished.Contains(r.Method)))
            .OrderBy(g => g.CreatedAt).Select(g => g.Id).ToListAsync(ct);
        if (needed.Count == 0) return 0;
        var budget = services.GetRequiredService<AiBudget>();
        var month = await budget.ThisMonthAsync(ct);
        var running = await db.Jobs.CountAsync(j => j.Status == JobStatus.Queued || j.Status == JobStatus.Running, ct);
        var room = Math.Min(QueuePerStart, Math.Min(Math.Max(0, month.ImageLimit - month.Images) / CatalogRun.MaxAttempts, Math.Max(0, options.MaxQueuedJobsPerAccount - running)));
        if (room == 0) return 0;
        var tries = await NextBackfillTriesAsync(db, needed, ct);
        var queue = services.GetRequiredService<JobQueue>();
        var jobs = new List<Job>();
        foreach (var (id, attempt) in needed.Where(tries.ContainsKey).Select(id => (id, tries[id])).Take(room))
        {
            var number = (await db.Revisions.Where(r => r.GarmentId == id).MaxAsync(r => (int?)r.Number, ct) ?? 0) + 1;
            var presentation = await db.Garments.Where(g => g.Id == id).Select(g => g.Presentation).FirstAsync(ct);
            var revision = new PhotoRevision { OwnerId = owner, GarmentId = id, Number = number, Instruction = CatalogPlan.RedoInstruction, Presentation = presentation };
            var job = new Job { OwnerId = owner, Kind = "revise", GarmentId = id, RevisionId = revision.Id, RequestId = RequestId(id, attempt), Background = true };
            revision.JobId = job.Id;
            db.Revisions.Add(revision);
            db.Jobs.Add(job);
            jobs.Add(job);
        }
        if (jobs.Count == 0) return 0;
        await db.SaveChangesAsync(ct);
        // A send that fails leaves the job queued in the database; opening the piece sends it again.
        foreach (var job in jobs) try { await queue.EnqueueBackgroundAsync(job); } catch (Exception) { }
        return jobs.Count;
    }

    // Which try each piece's backfill redo is on. A piece is left out once a try finished, failed for a reason other
    // than a busy service, is still running, or it's had MaxBackfillTries.
    public static async Task<Dictionary<Guid, int>> NextBackfillTriesAsync(CloakroomDb db, IReadOnlyCollection<Guid> ids, CancellationToken ct = default)
    {
        var earlier = await db.Jobs.AsNoTracking().Where(j => j.RequestId != null && j.RequestId.StartsWith("catalog-backfill:") && j.GarmentId != null && ids.Contains(j.GarmentId.Value))
            .Select(j => new { GarmentId = j.GarmentId!.Value, RequestId = j.RequestId!, j.Status, j.Error }).ToListAsync(ct);
        var byGarment = earlier.Where(j => j.RequestId.StartsWith(RequestId(j.GarmentId), StringComparison.Ordinal)).ToLookup(j => j.GarmentId);
        var next = new Dictionary<Guid, int>();
        foreach (var id in ids)
        {
            var tried = byGarment[id].ToList();
            if (tried.Count >= MaxBackfillTries) continue;
            if (tried.Any(j => j.Status != JobStatus.Failed || !PhotoFailures.IsTransientError(j.Error))) continue;
            next[id] = tried.Count + 1;
        }
        return next;
    }
}
