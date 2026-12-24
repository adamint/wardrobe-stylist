using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record PackingListItemInput(Guid? Id, string? Label, int? Quantity, string? Activity, Guid? GarmentId);

public sealed record PackingListInput(string? Name, List<PackingListItemInput>? Items, int? ExpectedVersion);

public sealed record SaveAsListInput(string? Name);

public sealed record PackingListItemView(Guid Id, string Label, int? Quantity, string? Activity, Guid? GarmentId);

public sealed record PackingListView(Guid Id, string Name, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt, int Version, List<PackingListItemView> Items);

public sealed record MergeResult(int Added, int Duplicates, int Skipped);

public static partial class PackingLists
{
    public const int MaxItems = 300;

    // "Socks ×5" on a trip, so the quantity travels with the line without a separate field.
    public static string LineLabel(string label, int? quantity) => quantity > 1 ? $"{label} ×{quantity}" : label;

    public static (string Label, int? Quantity) SplitLabel(string line)
    {
        var m = QuantityPattern().Match(line.Trim());
        return m.Success ? (m.Groups["label"].Value.Trim(), int.Parse(m.Groups["q"].Value)) : (line.Trim(), null);
    }

    // "Socks ×5", "Socks x 5" or "Socks (5)". A bare "x" needs a space before it so "Box12" stays a label.
    [GeneratedRegex(@"^(?<label>.+?)(?:\s*×\s*|\s+x\s*|\s*\()(?<q>\d{1,2})\)?$", RegexOptions.IgnoreCase)]
    private static partial Regex QuantityPattern();

    private static string Key(string line) => SplitLabel(line).Label.ToLowerInvariant();

    // An item tagged for an activity goes only on trips that include it, at any stop. A trip with no activities takes
    // only untagged items.
    private static bool ForTrip(PackingListItem item, Trip t)
    {
        if (string.IsNullOrWhiteSpace(item.Activity)) return true;
        var key = Occasions.ActivityKey(item.Activity);
        return t.Activities.Concat(t.Stops.SelectMany(s => s.Activities))
            .Any(a => string.Equals(a, item.Activity, StringComparison.OrdinalIgnoreCase) || (key is not null && Occasions.ActivityKey(a) == key));
    }

    // Adds a saved list to a trip's checklist. Lines already on the trip aren't added twice, and items for
    // an activity the trip doesn't include are left out. Everything that comes from a list survives regeneration.
    // `deleted` holds pieces in Recently deleted, which are skipped rather than added as a plain line.
    public static MergeResult Merge(Trip t, PackingList list, IReadOnlyDictionary<Guid, string> garments, IReadOnlySet<Guid>? deleted = null)
    {
        int added = 0, duplicates = 0, skipped = 0;
        var reason = $"From your {list.Name} list.";
        foreach (var item in list.Items.OrderBy(i => i.Order))
        {
            if (!ForTrip(item, t) || (item.GarmentId is { } hidden && deleted?.Contains(hidden) == true)) { skipped++; continue; }
            if (item.GarmentId is { } gid && garments.TryGetValue(gid, out var name))
            {
                var existing = t.Entries.FirstOrDefault(e => e.Kind == "garment" && e.GarmentId == gid);
                if (existing is not null)
                {
                    existing.Pinned = existing.Manual = true;
                    existing.Reason ??= reason;
                    duplicates++;
                    continue;
                }
                t.Entries.Add(new TripEntry { Kind = "garment", Label = name, GarmentId = gid, Manual = true, Pinned = true, Reason = reason });
                added++;
                continue;
            }
            var key = Key(item.Label);
            var same = t.Entries.FirstOrDefault(e => TripService.Packable(e) && Key(e.Label) == key);
            if (same is not null)
            {
                // A generated line the list also asks for becomes the person's, so a refresh can't drop it, and says
                // which list it came from. It keeps the larger quantity, so "Socks ×5" from the list isn't lost to a
                // bare generated "Socks". A thing to buy that the person's own list packs is one they already have.
                if (same.Kind == "missing") (same.Kind, same.Reason) = ("checklist", null);
                if (!same.Manual) same.Reason ??= reason;
                same.Manual = true;
                var (label, quantity) = SplitLabel(same.Label);
                if (item.Quantity > (quantity ?? 1)) same.Label = LineLabel(label, item.Quantity);
                duplicates++;
                continue;
            }
            t.Entries.Add(new TripEntry { Kind = "checklist", Label = LineLabel(item.Label, item.Quantity), Manual = true, Reason = reason });
            added++;
        }
        Dedupe(t);
        return new MergeResult(added, duplicates, skipped);
    }

    // One pack-list line per garment and per label. A checklist line naming a wardrobe piece on the list, or a thing
    // to buy, folds into it: wardrobe pieces win, then checklist lines, then things to buy. The kept line is packed,
    // pinned or the person's own if either was. Two different garments that share a name stay separate.
    public static bool Dedupe(Trip t)
    {
        static int Rank(TripEntry e) => e.GarmentId is not null ? 0 : e.Kind == "missing" ? 2 : 1;
        var kept = new List<TripEntry>();
        var drop = new List<TripEntry>();
        foreach (var e in t.Entries.Where(TripService.Packable).OrderBy(Rank))
        {
            var key = Key(e.Label);
            var into = kept.FirstOrDefault(k => e.GarmentId is { } g ? k.GarmentId == g : Key(k.Label) == key);
            if (into is null) { kept.Add(e); continue; }
            if (e.Kind != "missing" && (into.Reason is null || (!into.Manual && e.Manual))) into.Reason = e.Reason ?? into.Reason;
            into.Packed |= e.Packed;
            into.Pinned |= e.Pinned;
            into.Manual |= e.Manual;
            if (into.GarmentId is null && SplitLabel(e.Label).Quantity is { } more && more > (SplitLabel(into.Label).Quantity ?? 1))
                into.Label = LineLabel(SplitLabel(into.Label).Label, more);
            drop.Add(e);
        }
        t.Entries.RemoveAll(drop.Contains);
        return drop.Count > 0;
    }

    // Everything on the trip's pack list, once each. Things still to buy aren't part of a reusable list.
    public static List<PackingListItem> FromTrip(Trip t)
    {
        var items = new List<PackingListItem>();
        foreach (var e in t.Entries.Where(e => TripService.Packable(e) && e.Kind != "missing"))
        {
            var (label, quantity) = SplitLabel(e.Label);
            if (label.Length == 0) continue;
            if (e.GarmentId is { } gid ? items.Any(i => i.GarmentId == gid) : items.Any(i => i.GarmentId is null && Key(i.Label) == Key(label))) continue;
            items.Add(new PackingListItem { Label = Trim(label, 200), Quantity = quantity, GarmentId = e.Kind == "garment" ? e.GarmentId : null, Order = items.Count });
            if (items.Count == MaxItems) break;
        }
        return items;
    }

    public static string CleanName(string? name)
    {
        var clean = name?.Trim() ?? "";
        if (clean.Length == 0) throw new ServiceException("Give the list a name.");
        if (clean.Length > 100) throw new ServiceException("Keep the name under 100 characters.");
        return clean;
    }

    private static string Trim(string value, int max) => value.Length > max ? value[..max] : value;

    // Replaces the list's items with the input, keeping ids that still exist so edits update in place.
    public static void ApplyItems(PackingList list, IEnumerable<PackingListItemInput> input)
    {
        var rows = input.Where(i => !string.IsNullOrWhiteSpace(i.Label)).ToList();
        if (rows.Count > MaxItems) throw new ServiceException($"A list holds up to {MaxItems} items.");
        var seen = new HashSet<string>();
        var keep = new List<PackingListItem>();
        foreach (var row in rows)
        {
            var label = row.Label!.Trim();
            if (label.Length > 200) throw new ServiceException("Keep each item under 200 characters.");
            if (row.Quantity is < 1 or > 99) throw new ServiceException($"Use a quantity from 1 to 99 for {label}.");
            var activity = row.Activity?.Trim().ToLowerInvariant() is { Length: > 0 } a ? Trim(a, 60) : null;
            // "Sunscreen" for hiking and "Sunscreen" for the beach are different rows; only exact repeats collapse.
            if (!seen.Add($"{(row.GarmentId is { } g ? g.ToString() : Key(label))}\n{activity}")) continue;
            var item = (row.Id is { } id ? list.Items.FirstOrDefault(i => i.Id == id) : null) ?? new PackingListItem { PackingListId = list.Id };
            item.Label = label;
            item.Quantity = row.Quantity is >= 1 and <= 99 ? row.Quantity : null;
            item.Activity = activity;
            item.GarmentId = row.GarmentId;
            item.Order = keep.Count;
            keep.Add(item);
        }
        list.Items.RemoveAll(i => !keep.Contains(i));
        foreach (var item in keep.Where(i => !list.Items.Contains(i))) list.Items.Add(item);
    }
}

public sealed class PackingListService(CloakroomDb db, CurrentAccount current, TripService trips)
{
    private IQueryable<PackingList> Lists => db.Set<PackingList>().Include(l => l.Items);

    public async Task<object> ListAsync()
    {
        var lists = await db.Set<PackingList>().AsNoTracking().OrderBy(l => l.Name)
            .Select(l => new { l.Id, l.Name, items = l.Items.Count, l.UpdatedAt, l.Version }).ToListAsync();
        return lists;
    }

    private async Task<PackingList> FindAsync(Guid id) =>
        await Lists.FirstOrDefaultAsync(l => l.Id == id) ?? throw new ServiceException("That packing list wasn't found.", 404);

    public async Task<PackingListView> GetAsync(Guid id) => View(await FindAsync(id));

    private static PackingListView View(PackingList l) => new(
        l.Id, l.Name, l.CreatedAt, l.UpdatedAt, l.Version,
        l.Items.OrderBy(i => i.Order).Select(i => new PackingListItemView(i.Id, i.Label, i.Quantity, i.Activity, i.GarmentId)).ToList());

    public async Task<PackingListView> CreateAsync(PackingListInput input)
    {
        var list = new PackingList { OwnerId = current.Id, Name = PackingLists.CleanName(input.Name) };
        PackingLists.ApplyItems(list, input.Items ?? []);
        db.Add(list);
        await db.SaveChangesAsync();
        return View(list);
    }

    public async Task<PackingListView> UpdateAsync(Guid id, PackingListInput input)
    {
        var list = await FindAsync(id);
        if (input.ExpectedVersion is int v && v != list.Version) throw new ServiceException("This list changed on another device. Reload first.", 409);
        if (input.Name is not null) list.Name = PackingLists.CleanName(input.Name);
        if (input.Items is not null) PackingLists.ApplyItems(list, input.Items);
        list.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return View(list);
    }

    public async Task DeleteAsync(Guid id)
    {
        db.Remove(await FindAsync(id));
        await db.SaveChangesAsync();
    }

    public async Task<object> ApplyAsync(Guid tripId, Guid listId)
    {
        var list = await FindAsync(listId);
        var trip = await trips.FindAsync(tripId);
        var ids = list.Items.Where(i => i.GarmentId != null).Select(i => i.GarmentId!.Value).ToList();
        var garments = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id) && g.Status != GarmentStatus.Archived).ToDictionaryAsync(g => g.Id, g => g.Name);
        var deleted = (await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AsNoTracking().Where(g => g.DeletedAt != null && ids.Contains(g.Id))
            .Select(g => g.Id).ToListAsync()).ToHashSet();
        var result = PackingLists.Merge(trip, list, garments, deleted);
        trip.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync("This trip changed on another device. Reload first.");
        return new { trip = await trips.GetAsync(tripId, trip), result.Added, result.Duplicates, result.Skipped };
    }

    public async Task<PackingListView> SaveFromTripAsync(Guid tripId, SaveAsListInput input)
    {
        var trip = await trips.FindAsync(tripId);
        var list = new PackingList { OwnerId = current.Id, Name = PackingLists.CleanName(input.Name) };
        foreach (var item in PackingLists.FromTrip(trip))
        {
            item.PackingListId = list.Id;
            list.Items.Add(item);
        }
        if (list.Items.Count == 0) throw new ServiceException("This trip's list is empty.");
        db.Add(list);
        await db.SaveChangesAsync();
        return View(list);
    }

    private async Task SaveAsync(string conflict = "This list changed on another device. Reload first.")
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ServiceException(conflict, 409);
        }
    }
}

public static class PackingListEndpoints
{
    public static void MapPackingListEndpoints(this RouteGroupBuilder api)
    {
        static PackingListService S(CloakroomDb db, CurrentAccount current, TripService trips) => new(db, current, trips);

        api.MapGet("/packing-lists", (CloakroomDb db, CurrentAccount c, TripService t) => S(db, c, t).ListAsync());
        api.MapPost("/packing-lists", async (PackingListInput input, CloakroomDb db, CurrentAccount c, TripService t) => Results.Ok(await S(db, c, t).CreateAsync(input)));
        api.MapGet("/packing-lists/{id:guid}", (Guid id, CloakroomDb db, CurrentAccount c, TripService t) => S(db, c, t).GetAsync(id));
        api.MapPatch("/packing-lists/{id:guid}", async (Guid id, PackingListInput input, CloakroomDb db, CurrentAccount c, TripService t) =>
            Results.Ok(await S(db, c, t).UpdateAsync(id, input)));
        api.MapDelete("/packing-lists/{id:guid}", async (Guid id, bool? confirm, CloakroomDb db, CurrentAccount c, TripService t) =>
        {
            if (confirm != true) return Errors.Bad("Deleting is permanent. Confirm to continue.");
            await S(db, c, t).DeleteAsync(id);
            return Results.NoContent();
        });
        api.MapPost("/trips/{id:guid}/packing-lists/{listId:guid}", async (Guid id, Guid listId, CloakroomDb db, CurrentAccount c, TripService t) =>
            Results.Ok(await S(db, c, t).ApplyAsync(id, listId)));
        api.MapPost("/trips/{id:guid}/save-as-list", async (Guid id, SaveAsListInput input, CloakroomDb db, CurrentAccount c, TripService t) =>
            Results.Ok(await S(db, c, t).SaveFromTripAsync(id, input)));
    }
}
