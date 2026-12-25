using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record SizeInput(string? Category, string? Brand, string? Size, string? Fit, string? Notes);

// Verified sizes come from pieces marked as fitting well and from sizes entered by hand.
// Advice ranks that evidence: same brand and category first, then the same brand, then the category across brands.
public sealed class SizingService(CloakroomDb db, LinkBuilder links)
{
    private sealed record Item(string Category, string Slot, string? Brand, string Size, string Fit, string? Name, string? Notes, Guid? GarmentId, Guid? EntryId);

    private static readonly Dictionary<string, string[]> RelevantMeasurements = new()
    {
        ["top"] = ["neck", "chest", "sleeve", "shoulder"],
        ["layer"] = ["chest", "sleeve", "shoulder"],
        ["outerwear"] = ["chest", "sleeve", "shoulder"],
        ["bottom"] = ["waist", "hips", "inseam"],
        ["dress"] = ["chest", "waist", "hips"],
        ["suit"] = ["chest", "sleeve", "shoulder", "waist", "inseam"],
        ["swim"] = ["chest", "waist", "hips"],
        ["shoes"] = ["shoe size", "foot length"],
        ["accessory"] = ["hat", "glove", "ring"],
    };

    public static readonly string[] MeasurementNames = ["height", "weight", "neck", "chest", "sleeve", "shoulder", "waist", "hips", "inseam", "shoe size", "foot length", "head", "wrist"];

    private async Task<List<Item>> ItemsAsync()
    {
        var garments = await db.Garments.AsNoTracking()
            .Where(g => g.Status != GarmentStatus.Draft && g.Size != null && g.Fit != null)
            .Select(g => new { g.Id, g.Category, g.Brand, g.Size, g.Fit, g.Name, g.FitNotes }).ToListAsync();
        var entries = await db.SizeEntries.AsNoTracking().OrderByDescending(e => e.CreatedAt).ToListAsync();
        return garments.Select(g => new Item(g.Category, Slots.ForCategory(g.Category), g.Brand, g.Size!, g.Fit!, g.Name, g.FitNotes, g.Id, null))
            .Concat(entries.Select(e => new Item(e.Category, Slots.ForCategory(e.Category), e.Brand, e.Size, e.Fit, null, e.Notes, null, e.Id)))
            .ToList();
    }

    private object View(Item i) => new
    {
        i.Category, i.Slot, i.Brand, i.Size, i.Fit, i.Notes,
        name = i.Name ?? char.ToUpperInvariant(i.Category[0]) + i.Category[1..],
        source = i.GarmentId is null ? "entered" : "garment",
        garmentId = i.GarmentId,
        entryId = i.EntryId,
        link = i.GarmentId is { } gid ? links.Garment(gid) : null,
    };

    private const int MaxListed = 12;

    public async Task<object> ListAsync()
    {
        var items = await ItemsAsync();
        var profile = await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync();
        // Pieces whose size is known but not how it fits, and sized pieces with no size yet. Neither counts as evidence.
        var active = await db.Garments.AsNoTracking()
            .Where(g => g.Status == GarmentStatus.Active && (g.Fit == null || g.Size == null || g.Size == ""))
            .OrderBy(g => g.Name)
            .Select(g => new { g.Id, g.Name, g.Category, g.Brand, g.Size, g.Fit }).ToListAsync();
        var missing = active.Where(g => string.IsNullOrWhiteSpace(g.Size) && SizeQuestions.IsSized(g.Category)).ToList();
        object Piece(Guid id, string name, string category, string? brand, string? size) =>
            new { garmentId = id, name, category, slot = Slots.ForCategory(category), brand, size, link = links.Garment(id) };
        return new
        {
            unrated = active.Where(g => g.Fit == null && !string.IsNullOrWhiteSpace(g.Size)).Take(MaxListed).Select(g => Piece(g.Id, g.Name, g.Category, g.Brand, g.Size)),
            missing = new { count = missing.Count, items = missing.Take(MaxListed).Select(g => Piece(g.Id, g.Name, g.Category, g.Brand, null)) },
            groups = items.GroupBy(i => i.Slot).OrderBy(g => Array.IndexOf(Slots.All, g.Key)).Select(g => new
            {
                slot = g.Key,
                good = g.Where(i => i.Fit == "good").Select(View),
                poor = g.Where(i => i.Fit != "good").Select(View),
            }),
            measurements = profile?.Measurements.Select(m => new { m.Name, m.Value }) ?? [],
            measurementNames = MeasurementNames,
        };
    }

    public async Task<object> AdviseAsync(string? brand, string? category)
    {
        if (string.IsNullOrWhiteSpace(category)) throw new ServiceException("Choose what kind of piece you're buying.");
        category = Categories.Normalize(category);
        brand = string.IsNullOrWhiteSpace(brand) ? null : brand.Trim();
        var slot = Slots.ForCategory(category);
        var items = await ItemsAsync();
        bool SameBrand(Item i) => brand is not null && string.Equals(i.Brand?.Trim(), brand, StringComparison.OrdinalIgnoreCase);

        var inSlot = items.Where(i => i.Slot == slot).ToList();
        var tiers = new[]
        {
            (Name: "brand-category", Items: inSlot.Where(i => SameBrand(i) && Categories.Same(i.Category, category)).ToList()),
            (Name: "brand", Items: inSlot.Where(i => SameBrand(i) && !Categories.Same(i.Category, category)).ToList()),
            (Name: "category", Items: inSlot.Where(i => !SameBrand(i)).ToList()),
        };

        string? suggestion = null;
        var confidence = "none";
        var reasons = new List<string>();
        foreach (var (name, tierItems) in tiers)
        {
            var good = tierItems.Where(i => i.Fit == "good").ToList();
            if (good.Count == 0) continue;
            var top = good.GroupBy(i => Normalize(i.Size)).OrderByDescending(g => g.Count()).First();
            suggestion = top.First().Size;
            var count = top.Count();
            var where = brand is null ? "" : $" from {brand}";
            (confidence, var reason) = name switch
            {
                "brand-category" => (count > 1 ? "high" : "medium", $"{Pieces(count)}{where} in {suggestion} fit you well."),
                "brand" => ("medium", $"{Pieces(count)}{where} in {suggestion} fit well, though not the same kind of piece. Check the brand's chart."),
                _ => ("low", CrossBrand(good, brand)),
            };
            reasons.Add(reason);
            break;
        }

        // A size that didn't fit is useful evidence too, especially from the same brand.
        var poor = inSlot.Where(i => i.Fit != "good" && (SameBrand(i) || brand is null)).ToList();
        foreach (var p in poor.Take(3))
            reasons.Add($"{(p.Brand ?? "A")} {p.Category} in {p.Size} was too {(p.Fit == "small" ? "small" : "big")}.");
        if (suggestion is null && poor.FirstOrDefault(p => SameBrand(p)) is { } hint)
        {
            suggestion = hint.Fit == "small" ? $"A size up from {hint.Size}" : $"A size down from {hint.Size}";
            confidence = "low";
        }
        if (suggestion is null) reasons.Add("There's no verified size for this kind of piece yet. Mark pieces that fit well, or add a size you know.");

        var profile = await db.StyleProfiles.AsNoTracking().FirstOrDefaultAsync();
        var wanted = RelevantMeasurements.GetValueOrDefault(slot, []);
        var measurements = profile?.Measurements.Where(m => wanted.Contains(m.Name)).Select(m => new { m.Name, m.Value }).ToList() ?? [];

        return new
        {
            brand,
            category,
            slot,
            suggestion,
            confidence,
            reasons,
            evidence = tiers.SelectMany(t => t.Items).Where(i => i.Fit == "good").Take(8).Select(View),
            avoid = poor.Take(5).Select(View),
            measurements,
        };
    }

    private static string CrossBrand(List<Item> good, string? brand)
    {
        var byBrand = good.GroupBy(i => i.Brand ?? "Unbranded").Take(4)
            .Select(g => $"{g.Key} in {g.GroupBy(i => Normalize(i.Size)).OrderByDescending(x => x.Count()).First().First().Size}");
        var lead = brand is null ? "What fits you well" : "Nothing from this brand yet. Elsewhere";
        return $"{lead}: {string.Join(", ", byBrand)}. Sizing varies by brand, so check its chart against your measurements.";
    }

    private static string Pieces(int n) => n == 1 ? "One piece" : $"{n} pieces";
    private static string Normalize(string size) => string.Join(' ', size.Trim().ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries));

    public async Task<object> AddAsync(SizeInput input)
    {
        if (string.IsNullOrWhiteSpace(input.Category) || string.IsNullOrWhiteSpace(input.Size)) throw new ServiceException("Enter what kind of piece and the size.");
        if (input.Fit is not (null or "good" or "small" or "large")) throw new ServiceException("Fit is good, small or large.");
        if (input.Size.Trim().Length > GarmentLimits.Size) throw new ServiceException($"Keep the size under {GarmentLimits.Size} characters.");
        if (input.Brand?.Trim().Length > GarmentLimits.Label) throw new ServiceException($"Keep the brand under {GarmentLimits.Label} characters.");
        if (input.Notes?.Trim().Length > GarmentLimits.FitNotes) throw new ServiceException($"Keep the notes under {GarmentLimits.FitNotes} characters.");
        if (input.Category.Trim().Length > 60) throw new ServiceException("Choose the kind of piece from the list.");
        var entry = new SizeEntry
        {
            Category = Categories.Normalize(input.Category),
            Brand = string.IsNullOrWhiteSpace(input.Brand) ? null : input.Brand.Trim(),
            Size = input.Size.Trim(),
            Fit = input.Fit ?? "good",
            Notes = string.IsNullOrWhiteSpace(input.Notes) ? null : input.Notes.Trim(),
        };
        db.SizeEntries.Add(entry);
        await db.SaveChangesAsync();
        return new { entry.Id };
    }

    public async Task DeleteAsync(Guid id)
    {
        var entry = await db.SizeEntries.FirstOrDefaultAsync(e => e.Id == id) ?? throw new ServiceException("Size not found.", 404);
        db.SizeEntries.Remove(entry);
        await db.SaveChangesAsync();
    }
}

public static class SizingEndpoints
{
    public static void MapSizingEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);
        api.MapGet("/sizes", (SizingService s) => s.ListAsync());
        api.MapGet("/sizes/advice", (string? brand, string? category, SizingService s) => s.AdviseAsync(brand, category));
        api.MapPost("/sizes", (SizeInput input, SizingService s) => s.AddAsync(input));
        api.MapDelete("/sizes/{id:guid}", async (Guid id, SizingService s) => { await s.DeleteAsync(id); return Results.NoContent(); });
    }
}
