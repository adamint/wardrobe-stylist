using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

// Catalog photos ChatGPT draws with its own image tool: the brief it draws from, and the hand-in that runs the result
// through the same checks as Cloakroom's own attempts.
public sealed partial class GarmentService
{
    public async Task<(CatalogBriefResult Brief, Garment Garment, CatalogPhotoState State)> CatalogBriefAsync(Guid id, string? instruction, CancellationToken ct = default)
    {
        var g = await FindAsync(id);
        var media = await db.Media.AsNoTracking()
            .Where(m => m.GarmentId == id && (m.Kind == "original" || m.Kind == "view" || m.Kind == "listing")).ToListAsync(ct);
        var revisions = await db.Revisions.AsNoTracking().Where(r => r.GarmentId == id).ToListAsync(ct);
        var sibling = await CatalogSources.SiblingAsync(db, g, ct);
        var brief = CatalogBrief.Build(g, media, sibling, revisions, string.IsNullOrWhiteSpace(instruction) ? null : instruction.Trim());
        if (brief.References.Count == 0) throw new ServiceException("There's no photo of this piece to work from. Add one first.", 409);
        var intakeRunning = await db.Jobs.AsNoTracking().AnyAsync(j => j.GarmentId == id && (j.Kind == "intake" || j.Kind == "promote")
            && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct);
        return (brief, g, CatalogProgress.Of(g, revisions, intakeRunning));
    }

    // Stores the image and queues its check. Retries with the same request_id return the first hand-in.
    public async Task<PhotoRevision> SubmitCatalogPhotoAsync(Guid id, Func<CancellationToken, Task<Stream>> open, string requestId, CancellationToken ct = default)
    {
        if (!options.Value.OptionalProcessingEnabled) throw new ServiceException("Photo processing is paused right now. The piece keeps its current photo.", 503);
        var g = await FindAsync(id);
        var prior = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.OwnerId == current.Id && j.RequestId == requestId, ct);
        if (prior?.RevisionId is { } priorRevision) return await db.Revisions.FirstAsync(r => r.Id == priorRevision, ct);
        if (await db.StyleProfiles.AsNoTracking().Select(p => p.AiOptOut).FirstOrDefaultAsync(ct))
            throw new ServiceException("AI is turned off in Settings, so a submitted photo can't be checked. Turn it on to use one.", 409);
        if (g.OriginalAssetId is null && !await db.Media.AnyAsync(m => m.GarmentId == id && m.Kind == "listing", ct))
            throw new ServiceException("There's no photo of this piece to check the new one against. Add one first.", 409);
        await EnforceLimitsAsync(ct);

        MediaAsset asset;
        await using (var content = await open(ct)) asset = await StoreAsync(content, CatalogSubmission.AssetKind, id, ct);
        for (var attempt = 1; ; attempt++)
        {
            var (revision, job) = await CatalogSubmission.QueueAsync(db, g, asset.Id, requestId, ct);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex is not DbUpdateConcurrencyException)
            {
                // Same race as RequestRevisionAsync: the unique (garment, number) index or request_id turned this one away.
                db.Entry(revision).State = EntityState.Detached;
                db.Entry(job).State = EntityState.Detached;
                var winner = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.OwnerId == current.Id && j.RequestId == requestId, ct);
                if (winner?.RevisionId is { } winnerRevision || attempt >= 3)
                {
                    await DiscardBlobsAsync([asset]);
                    if (winner?.RevisionId is { } won) return await db.Revisions.FirstAsync(r => r.Id == won, ct);
                    throw new ServiceException("Another edit started at the same moment. Try again.", 409);
                }
                continue;
            }
            await EnqueueAsync(job);
            return revision;
        }
    }
}
