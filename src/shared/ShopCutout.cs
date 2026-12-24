using Microsoft.EntityFrameworkCore;

namespace Cloakroom;

// When a shop photo becomes a piece's picture, it goes through the catalog pipeline like any other photo: the shop's
// background is cut out, and the cutout is applied once it passes the checks. Until then the shop photo shows as it is.
public static class ShopCutout
{
    public const string Instruction = "Use the shop's photo";

    // Queues a cutout of the garment's chosen shop photo, or returns null when there's nothing to do. The caller saves and
    // sends the job. When the cutout of that photo is already the piece's photo, it's shown again rather than made twice.
    public static async Task<Job?> QueueAsync(CloakroomDb db, Garment g, CancellationToken ct = default)
    {
        if (g.ImageSource != "listing" || g.ListingAssetId is not { } source) return null;
        var revisions = await db.Revisions.Where(r => r.GarmentId == g.Id).ToListAsync(ct);
        revisions = revisions.Concat(db.ChangeTracker.Entries<PhotoRevision>()
            .Where(e => e.State == EntityState.Added && e.Entity.GarmentId == g.Id).Select(e => e.Entity)).DistinctBy(r => r.Id).ToList();

        if (!g.UseOriginal && revisions.FirstOrDefault(r => r.Id == g.ApprovedRevisionId) is { Status: RevisionStatus.Approved } current && current.SourceAssetId == source)
        {
            g.ImageSource = "photo";
            await GarmentDisplay.ApplyAsync(db, g, ct);
            return null;
        }
        if (revisions.Any(r => r.SourceAssetId == source && r.Status is RevisionStatus.Pending or RevisionStatus.Ready)) return null;

        var revision = new PhotoRevision
        {
            OwnerId = g.OwnerId,
            GarmentId = g.Id,
            Number = (revisions.Max(r => (int?)r.Number) ?? 0) + 1,
            Instruction = Instruction,
            Presentation = g.Presentation,
            SourceAssetId = source,
        };
        var job = new Job { OwnerId = g.OwnerId, Kind = "revise", GarmentId = g.Id, RevisionId = revision.Id, RequestId = $"shop-cutout-{revision.Id:N}" };
        revision.JobId = job.Id;
        db.Revisions.Add(revision);
        db.Jobs.Add(job);
        return job;
    }
}
