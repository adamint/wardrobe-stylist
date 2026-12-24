using Microsoft.EntityFrameworkCore;

namespace Cloakroom;

// Labels found by the AI, a listing, a receipt or a match fill themselves in. A field the person set or confirmed is never
// overwritten; a different finding for it is left as a suggestion. Every value filled in is remembered with what it replaced,
// so it can be undone in one tap.
public static class AutoLabels
{
    public static readonly string[] Fields = ["name", "category", "color", "pattern", "formality", "seasons", "occasions", "brand", "fabric", "size", "styleCode"];

    // When two sources disagree, the more trustworthy one wins: the person's own words, then the maker's listing, then
    // what they bought (a receipt, the retailer), then a printed tag, then what the AI read from the photo.
    public static int Rank(string? source) => source switch
    {
        "details" => 5,
        "listing" or "manufacturer" => 4,
        "purchase" or "receipt" or "order" or "retailer" => 3,
        "tag" => 2,
        _ => 1,
    };

    public static string? Current(Garment g, string field) => field switch
    {
        "name" => g.Name,
        "category" => g.Category is "unknown" or "" ? null : g.Category,
        "color" => g.Color,
        "pattern" => g.Pattern,
        "formality" => g.Formality,
        "seasons" => g.Seasons.Count == 0 ? null : string.Join(",", g.Seasons),
        "occasions" => g.Occasions.Count == 0 ? null : string.Join(",", g.Occasions),
        "brand" => g.Brand,
        "fabric" => g.Fabric,
        "size" => g.Size,
        "styleCode" => g.StyleCode,
        _ => null,
    };

    public static void Set(Garment g, string field, string? value)
    {
        value = string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        switch (field)
        {
            case "name": if (value is not null) g.Name = value; break;
            case "category": g.Category = value is null ? "unknown" : Categories.Normalize(value); break;
            case "color": g.Color = value; break;
            case "pattern": g.Pattern = value; break;
            case "formality": g.Formality = value; break;
            case "seasons": g.Seasons = List(value); break;
            case "occasions": g.Occasions = List(value); break;
            case "brand": g.Brand = value; break;
            case "fabric": g.Fabric = value; break;
            case "size": g.Size = value; break;
            case "styleCode": g.StyleCode = value; break;
        }
    }

    // Fills the field in unless the person confirmed it or a more trustworthy source already did. Returns whether it changed.
    public static bool Apply(Garment g, string field, string? value, string source, double confidence = 0.8)
    {
        if (string.IsNullOrWhiteSpace(value) || !Fields.Contains(field)) return false;
        var current = Current(g, field);
        if (string.Equals(current, value.Trim(), StringComparison.OrdinalIgnoreCase)) return false;
        if (g.ConfirmedFields.Contains(field))
        {
            g.Suggestions.RemoveAll(s => s.Field == field);
            g.Suggestions.Add(new LabelSuggestion { Field = field, Value = value.Trim(), Source = source, Confidence = confidence });
            return false;
        }
        var filled = g.AutoFilled.LastOrDefault(a => a.Field == field);
        var stillFilled = filled is not null && string.Equals(filled.Value, current, StringComparison.OrdinalIgnoreCase);
        if (stillFilled && Rank(filled!.Source) > Rank(source)) return false;
        // Undo goes back to what the person had, not to an earlier automatic value.
        var previous = stillFilled ? filled!.Previous : current;
        g.AutoFilled.RemoveAll(a => a.Field == field);
        Set(g, field, value);
        g.AutoFilled.Add(new AutoFill { Field = field, Value = Clip(Current(g, field) ?? "", 200), Previous = previous is null ? null : Clip(previous, 500), Source = source });
        g.Suggestions.RemoveAll(s => s.Field == field);
        return true;
    }

    // Puts back what the fields held before they were filled in, and counts the result as the person's choice, so
    // the same finding doesn't fill them in again. Fields changed by hand since then are left alone. Null undoes all.
    public static List<string> Undo(Garment g, IReadOnlyCollection<string>? fields)
    {
        var undone = new List<string>();
        foreach (var fill in g.AutoFilled.Where(a => fields is null || fields.Contains(a.Field)).ToList())
        {
            g.AutoFilled.Remove(fill);
            if (!string.Equals(Current(g, fill.Field), fill.Value, StringComparison.OrdinalIgnoreCase)) continue;
            Set(g, fill.Field, fill.Previous);
            if (!g.ConfirmedFields.Contains(fill.Field)) g.ConfirmedFields.Add(fill.Field);
            g.Suggestions.RemoveAll(s => s.Field == fill.Field);
            undone.Add(fill.Field);
        }
        return undone;
    }

    // The person set the field by hand, so it no longer counts as filled in.
    public static void Confirmed(Garment g, string field) => g.AutoFilled.RemoveAll(a => a.Field == field);

    // Applies every waiting suggestion whose field isn't confirmed. Suggestions for confirmed fields stay.
    public static int ApplyPending(Garment g)
    {
        var applied = 0;
        foreach (var s in g.Suggestions.Where(s => !g.ConfirmedFields.Contains(s.Field)).OrderBy(s => Rank(s.Source)).ToList())
        {
            g.Suggestions.Remove(s);
            if (Apply(g, s.Field, s.Value, s.Source, s.Confidence)) applied++;
        }
        return applied;
    }

    private static List<string> List(string? value) =>
        (value ?? "").Split(',').Select(v => v.Trim().ToLowerInvariant()).Where(v => v.Length > 0).Distinct().ToList();

    private static string Clip(string s, int max) => s.Length <= max ? s : s[..max];
}

// New pieces wait in Review only when they need a person: a "Which one is yours?" question with several plausible
// matches, a photo that couldn't be made, or a likely duplicate. Everything else goes to the wardrobe once intake settles.
public static class DraftGate
{
    public static bool NeedsPerson(Garment g, RevisionStatus? latestRevision) =>
        g.PendingQuestion == Listings.ManyCandidatesQuestion || g.PossibleDuplicateOfId is not null || latestRevision == RevisionStatus.Failed;

    // busy: a job for this piece is still queued or running.
    public static bool ShouldSave(Garment g, bool busy, RevisionStatus? latestRevision) =>
        g.Status == GarmentStatus.Draft && !busy && g.ListingStatus != "searching" && !NeedsPerson(g, latestRevision);

    public static void Save(Garment g)
    {
        if (string.IsNullOrWhiteSpace(g.Name)) g.Name = Naming.Default(g);
        g.Status = GarmentStatus.Active;
        g.UpdatedAt = DateTimeOffset.UtcNow;
    }

    // Reads what the gate needs, counting rows added in this unit of work. ignoreJob is the job finishing now.
    public static async Task<bool> SettleAsync(CloakroomDb db, Garment g, Guid? ignoreJob = null, CancellationToken ct = default)
    {
        if (g.Status != GarmentStatus.Draft) return false;
        var busy = await db.Jobs.AnyAsync(j => j.GarmentId == g.Id && j.Id != ignoreJob && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct)
            || db.ChangeTracker.Entries<Job>().Any(e => e.State == EntityState.Added && e.Entity.GarmentId == g.Id && e.Entity.Id != ignoreJob);
        var stored = await db.Revisions.Where(r => r.GarmentId == g.Id).OrderByDescending(r => r.Number)
            .Select(r => new { r.Id, r.Number, r.Status }).FirstOrDefaultAsync(ct);
        var added = db.ChangeTracker.Entries<PhotoRevision>().Where(e => e.State == EntityState.Added && e.Entity.GarmentId == g.Id)
            .Select(e => e.Entity).MaxBy(r => r.Number);
        // A tracked row may have changed in memory since it was stored.
        RevisionStatus? latest = added is not null && (stored is null || added.Number > stored.Number) ? added.Status
            : stored is null ? null : db.Revisions.Local.FirstOrDefault(r => r.Id == stored.Id)?.Status ?? stored.Status;
        if (!ShouldSave(g, busy, latest)) return false;
        Save(g);
        return true;
    }
}
