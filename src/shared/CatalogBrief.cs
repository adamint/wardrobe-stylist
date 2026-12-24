using Microsoft.EntityFrameworkCore;

namespace Cloakroom;

// The stored photos a catalog photo works from and the sibling it may follow. The worker's own attempts and the brief
// ChatGPT gets both read them from here, so the two always start from the same references.
public static class CatalogSources
{
    public const int MaxCandidates = 6;

    // The person's photos first, then the confirmed listing's: photos of the garment's own colorway, when known, then the
    // chosen shop photo. Shop photos of an unconfirmed match never count, and neither do tag or label close-ups.
    public static List<MediaAsset> Order(Garment garment, IEnumerable<MediaAsset> media, HashSet<Guid>? colorway)
    {
        var all = media.OrderBy(m => m.CreatedAt).ToList();
        return all.Where(m => m.Id == garment.OriginalAssetId)
            .Concat(all.Where(m => m.Kind == "view" && m.View is not ("label" or "tag")).Take(2))
            .Concat(garment.MatchStatus == "confirmed"
                ? all.Where(m => m.Kind == "listing").OrderByDescending(m => colorway?.Contains(m.Id) == true)
                    .ThenByDescending(m => m.Id == garment.ListingAssetId).Take(3)
                : [])
            .Take(MaxCandidates).ToList();
    }

    // Another colorway of the same product whose AI catalog photo passed, to copy its layout and construction from.
    public static async Task<CatalogSibling?> SiblingAsync(CloakroomDb db, Garment garment, CancellationToken ct)
    {
        var rows = await db.Revisions.AsNoTracking()
            .Where(r => r.GarmentId != garment.Id && r.Method == CatalogMethod.Generated && r.AssetId != null
                && (r.Status == RevisionStatus.Approved || r.Status == RevisionStatus.Ready))
            .Join(db.Garments.AsNoTracking().Where(g => g.Status != GarmentStatus.Archived
                    && (g.Category == garment.Category || (garment.Brand != null && g.Brand == garment.Brand))),
                r => r.GarmentId, g => g.Id, (r, g) => new { r.AssetId, r.Number, r.Status, g.Id, g.Category, g.Name, g.Brand, g.StyleCode, g.Color })
            .Take(200).ToListAsync(ct);
        var latest = rows.GroupBy(r => r.Id)
            .Select(group => group.OrderByDescending(r => r.Status == RevisionStatus.Approved).ThenByDescending(r => r.Number).First()).ToList();
        var target = new CatalogSibling(garment.Id, Guid.Empty, garment.Category, garment.Name, garment.Brand, garment.StyleCode, garment.Color);
        return CatalogSiblings.Pick(target, latest.Select(r => new CatalogSibling(r.Id, r.AssetId!.Value, r.Category, r.Name, r.Brand, r.StyleCode, r.Color)));
    }
}

// A catalog photo made somewhere else (ChatGPT's own image tool) and handed in. It goes through the same cutout, color and
// texture fixes and the same checks as the worker's own attempts; it's applied when it passes and dropped when it doesn't.
public static class CatalogSubmission
{
    public const string Instruction = "Catalog photo made in ChatGPT";
    public const string AssetKind = "submitted";

    public static bool Is(string? instruction) => string.Equals((instruction ?? "").Trim(), Instruction, StringComparison.OrdinalIgnoreCase);

    // Queues the check of a stored submission. The caller saves and sends the job.
    public static async Task<(PhotoRevision Revision, Job Job)> QueueAsync(CloakroomDb db, Garment g, Guid assetId, string requestId, CancellationToken ct = default)
    {
        var number = (await db.Revisions.Where(r => r.GarmentId == g.Id).MaxAsync(r => (int?)r.Number, ct) ?? 0) + 1;
        var revision = new PhotoRevision
        {
            OwnerId = g.OwnerId,
            GarmentId = g.Id,
            Number = number,
            Instruction = Instruction,
            Presentation = g.Presentation,
            SourceAssetId = assetId,
        };
        var job = new Job { OwnerId = g.OwnerId, Kind = "revise", GarmentId = g.Id, RevisionId = revision.Id, RequestId = requestId };
        revision.JobId = job.Id;
        db.Revisions.Add(revision);
        db.Jobs.Add(job);
        return (revision, job);
    }

    // A catalog photo handed in with a new piece: checked by the intake job instead of a separate one, so the pipeline
    // doesn't make its own photo while ChatGPT's is waiting. Number 1, before any other version.
    public static PhotoRevision ForIntake(Garment g, Guid assetId, Guid intakeJobId) => new()
    {
        OwnerId = g.OwnerId,
        GarmentId = g.Id,
        Number = 1,
        Instruction = Instruction,
        Presentation = g.Presentation,
        SourceAssetId = assetId,
        JobId = intakeJobId,
    };

    // The handed-in photo the intake job should check, if there is one still waiting.
    public static PhotoRevision? WaitingForIntake(IEnumerable<PhotoRevision> revisions, Guid intakeJobId) =>
        revisions.FirstOrDefault(r => r.JobId == intakeJobId && r.Status == RevisionStatus.Pending && Is(r.Instruction) && r.SourceAssetId is not null);

    // A turned-down submission is hidden from the person's version history: nothing about the garment changed.
    public static bool Hidden(PhotoRevision r) => Is(r.Instruction) && r.Status is RevisionStatus.Discarded or RevisionStatus.Failed;
}

// Whether a piece still needs a catalog photo: one is only made, by Cloakroom or by ChatGPT, when it has none and none is on
// the way. A photo the person chose to keep (their original) counts as settled too.
public enum CatalogPhotoState { Needed, Making, Made }

public static class CatalogProgress
{
    public static CatalogPhotoState Of(Garment g, IEnumerable<PhotoRevision> revisions, bool intakeRunning)
    {
        var list = revisions.ToList();
        // Intake makes the first one, and any other pending version but a ChatGPT hand-in is a photo being made.
        if (intakeRunning || list.Any(r => r.Status == RevisionStatus.Pending && !CatalogSubmission.Is(r.Instruction))) return CatalogPhotoState.Making;
        if (g.UseOriginal) return CatalogPhotoState.Made;
        return list.FirstOrDefault(r => r.Id == g.ApprovedRevisionId) is { Status: RevisionStatus.Approved } approved && CatalogMethod.AutoApproves(approved.Method)
            ? CatalogPhotoState.Made
            : CatalogPhotoState.Needed;
    }
}

public sealed record CatalogBriefImage(Guid AssetId, string Role);

public sealed record CatalogBriefResult(string Prompt, IReadOnlyList<CatalogBriefImage> References, CatalogBriefImage? Sibling,
    string ColorTarget, IReadOnlyList<string> Pitfalls, IReadOnlyList<CatalogBriefImage> ListingImages);

// What ChatGPT needs to draw a catalog photo itself: the same references, prompt and color target the worker would use,
// and what went wrong in earlier attempts.
public static class CatalogBrief
{
    private const int MaxPitfalls = 4;

    public static CatalogBriefResult Build(Garment g, IReadOnlyList<MediaAsset> media, CatalogSibling? sibling,
        IReadOnlyList<PhotoRevision> revisions, string? instruction = null)
    {
        var ordered = CatalogSources.Order(g, media, null);
        var byId = ordered.ToDictionary(m => m.Id);
        // Without a vision check, the chosen shop photo is the one known to show the person's colorway.
        var candidates = ordered.Select(m => new CatalogCandidate(m.Id, m.Kind == "listing", m.Width ?? 0, m.Height ?? 0, m.Id == g.OriginalAssetId,
            Matches: m.Kind == "listing" && m.Id == g.ListingAssetId ? true : null)).ToList();
        var ranked = CatalogReferences.Rank(candidates).Take(sibling is null ? CatalogReferences.MaxReferences : 2).ToList();
        var references = ranked.Select(c => new CatalogBriefImage(c.AssetId, Role(g, byId[c.AssetId]))).ToList();

        var pitfalls = revisions
            .Where(r => r.Status is RevisionStatus.Failed or RevisionStatus.Discarded && !string.IsNullOrWhiteSpace(r.Error) && r.Instruction != ShopCutout.Instruction)
            .OrderByDescending(r => r.Number).Select(r => Pitfall(r.Error!)).Where(p => p.Length > 0).Distinct().Take(MaxPitfalls).ToList();

        var item = new CatalogItem(g.Category, g.Name, g.Color, g.Pattern, g.Brand, g.Presentation);
        var style = CatalogStyles.For(g.Category, g.Name);
        var count = references.Count + (sibling is null ? 0 : 1);
        var feedback = pitfalls.Select(p => new CatalogProblem("other", p)).ToList();
        var prompt = CatalogPrompt.Build(item, style, ranked.FirstOrDefault()?.Shop == true, Math.Max(1, count), instruction, feedback, sibling is not null);

        var colorTarget = "the garment's color as labeled" + (string.IsNullOrWhiteSpace(g.Color) ? "" : $" ({g.Color})");
        if (CatalogReferences.ColorTarget(ranked) is { } pick)
        {
            var index = ranked.IndexOf(pick) + 1;
            colorTarget = pick.Shop
                ? $"Image {index}, the shop's photo of this colorway: match its color exactly."
                : $"Image {index}, the person's own photo: match the color as it looks there, corrected for warm indoor light.";
            if (!string.IsNullOrWhiteSpace(g.Color)) colorTarget += $" The label calls it {g.Color}.";
        }
        if (sibling is not null) colorTarget += $" Never take color or texture from image {count}, the other colorway.";

        var listing = ordered.Where(m => m.Kind == "listing")
            .Select(m => new CatalogBriefImage(m.Id, m.Id == g.ListingAssetId ? "the chosen shop photo, same colorway" : "another shop photo; check its color before using it"))
            .ToList();
        return new CatalogBriefResult(prompt, references,
            sibling is null ? null : new CatalogBriefImage(sibling.AssetId, $"the same product in {sibling.Color ?? "another colorway"}, for layout and construction only"),
            colorTarget, pitfalls, listing);
    }

    private static string Role(Garment g, MediaAsset m) => m.Kind switch
    {
        "listing" => m.Id == g.ListingAssetId ? "the shop's photo of the colorway they own" : "a shop photo",
        "view" => $"the person's photo ({m.View ?? "another view"})",
        _ => "the person's photo",
    };

    // The reason without the wrapper text the person sees.
    private static string Pitfall(string error)
    {
        var text = error.Trim();
        foreach (var prefix in new[] { "Couldn't make a catalog photo:", "Couldn't make a catalog photo" })
            if (text.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) text = text[prefix.Length..].Trim();
        var cut = text.IndexOf(" Keep the original", StringComparison.OrdinalIgnoreCase);
        if (cut > 0) text = text[..cut];
        return text.Trim().TrimEnd('.');
    }
}
