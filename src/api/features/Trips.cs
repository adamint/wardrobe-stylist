using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record TripInput(
    string? Name, string? Destination, DateOnly? StartDate, DateOnly? EndDate, List<string>? Activities,
    string? DressCode, string? Walking, string? Luggage, bool? Laundry, bool? Reminders, int? ExpectedVersion);

public sealed record TripEntryInput(string? Label, Guid? GarmentId, int? Day, string? Event, string? Kind);

public sealed class TripService(CloakroomDb db, CurrentAccount current, OutfitService outfits, WeatherService weather, LinkBuilder links)
{
    // Guided packing asks one question at a time, picking the next one from what's still unknown.
    public static object? NextQuestion(Trip t)
    {
        if (string.IsNullOrWhiteSpace(t.Destination)) return new { field = "destination", question = "Where are you going?", kind = "text" };
        if (t.StartDate == default) return new { field = "dates", question = "When do you leave and come back?", kind = "dates" };
        if (t.Activities.Count == 0)
            return new
            {
                field = "activities", question = "What are you doing there?", kind = "multi",
                options = new[] { "business meetings", "wedding", "dinner out", "sightseeing", "hiking", "beach", "gym", "relaxing" },
            };
        if (t.Activities.Any(a => a is "wedding" or "business meetings" or "dinner out") && t.DressCode is null)
            return new
            {
                field = "dressCode",
                question = t.Activities.Contains("wedding") ? "What's the dress code for the wedding?" : "How dressed up do you need to be?",
                kind = "choice",
                options = new[] { "casual", "smart casual", "business", "cocktail", "black tie" },
            };
        if (t.Walking is null) return new { field = "walking", question = "How much walking?", kind = "choice", options = new[] { "a little", "a fair amount", "lots" } };
        if (t.Luggage is null) return new { field = "luggage", question = "What are you packing into?", kind = "choice", options = new[] { "backpack", "carry-on", "checked bag" } };
        if ((t.EndDate.DayNumber - t.StartDate.DayNumber) >= 4 && !t.Laundry && !t.Entries.Any())
            return new { field = "laundry", question = "Can you do laundry while you're away?", kind = "boolean" };
        return null;
    }

    public async Task<object> ListAsync()
    {
        var trips = await db.Trips.AsNoTracking().OrderBy(t => t.StartDate).ToListAsync();
        return trips.Select(t => new
        {
            t.Id, t.Name, t.Destination, t.StartDate, t.EndDate,
            total = t.Entries.Count,
            packed = t.Entries.Count(e => e.Packed),
            link = links.Trip(t.Id),
        });
    }

    public async Task<Trip> FindAsync(Guid id) =>
        await db.Trips.FirstOrDefaultAsync(t => t.Id == id) ?? throw new ServiceException("Trip not found.", 404);

    public async Task<object> GetAsync(Guid id, Trip? trip = null)
    {
        var t = trip ?? await FindAsync(id);
        var ids = t.Entries.Where(e => e.GarmentId != null).Select(e => e.GarmentId!.Value).ToList();
        var garments = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id)).ToDictionaryAsync(g => g.Id);
        return View(t, garments);
    }

    public object View(Trip t, Dictionary<Guid, Garment> garments) => new
    {
        t.Id, t.Name, t.Destination, t.StartDate, t.EndDate, t.Activities, t.DressCode, t.Walking, t.Luggage, t.Laundry, t.Reminders,
        t.WeatherSummary,
        nights = Math.Max(0, t.EndDate.DayNumber - t.StartDate.DayNumber),
        nextQuestion = NextQuestion(t),
        entries = t.Entries.OrderBy(e => e.Day ?? 999).ThenBy(e => e.Kind).Select(e => new
        {
            e.Id, e.Kind, e.Label, e.GarmentId, e.Day, e.Event, e.Pinned, e.Manual, e.Packed,
            image = e.GarmentId is { } gid && garments.TryGetValue(gid, out var g) && (g.ThumbnailAssetId ?? g.DisplayAssetId) is { } a ? links.Media(a) : null,
            slot = e.GarmentId is { } sid && garments.TryGetValue(sid, out var sg) ? Slots.ForCategory(sg.Category) : null,
        }),
        packed = t.Entries.Count(e => e.Packed),
        total = t.Entries.Count,
        t.Version,
        link = links.Trip(t.Id),
    };

    public async Task<Trip> CreateAsync(TripInput input)
    {
        var t = new Trip { OwnerId = current.Id };
        Apply(t, input);
        if (string.IsNullOrWhiteSpace(t.Name)) t.Name = string.IsNullOrWhiteSpace(t.Destination) ? "New trip" : $"Trip to {t.Destination}";
        db.Trips.Add(t);
        await db.SaveChangesAsync();
        return t;
    }

    private static void Apply(Trip t, TripInput input)
    {
        if (input.Name is { Length: > 0 }) t.Name = input.Name.Trim();
        if (input.Destination is not null) t.Destination = input.Destination.Trim();
        if (input.StartDate is { } s) t.StartDate = s;
        if (input.EndDate is { } e) t.EndDate = e;
        if (t.EndDate < t.StartDate) t.EndDate = t.StartDate;
        if (input.Activities is not null) t.Activities = input.Activities.Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct().ToList();
        if (input.DressCode is not null) t.DressCode = input.DressCode.Trim().ToLowerInvariant();
        if (input.Walking is not null) t.Walking = input.Walking;
        if (input.Luggage is not null) t.Luggage = input.Luggage;
        if (input.Laundry is bool l) t.Laundry = l;
        if (input.Reminders is bool r) t.Reminders = r;
        t.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public async Task<Trip> UpdateAsync(Guid id, TripInput input)
    {
        var t = await FindAsync(id);
        if (input.ExpectedVersion is int v && v != t.Version) throw new ServiceException("This trip changed on another device. Reload first.", 409);
        Apply(t, input);
        await SaveAsync();
        return t;
    }

    // Regenerating keeps everything the person pinned, added by hand, or already packed.
    public async Task<Trip> GenerateAsync(Guid id)
    {
        var t = await FindAsync(id);
        if (string.IsNullOrWhiteSpace(t.Destination) || t.StartDate == default) throw new ServiceException("Add a destination and dates first.");

        var days = Math.Max(1, t.EndDate.DayNumber - t.StartDate.DayNumber + 1);
        var forecast = new List<WeatherContext>();
        Place? place = null;
        try { place = await weather.GeocodeAsync(t.Destination); } catch (ServiceException) { }
        if (place is not null) forecast = await weather.ForecastAsync(place.Latitude, place.Longitude, t.StartDate, t.EndDate);
        var seasonal = WeatherService.Seasonal(t.StartDate, place?.Latitude,
            forecast.Count > 0 ? "" : "The trip is beyond the forecast range, so this uses typical weather for the season. Regenerate closer to the date.");
        t.WeatherSummary = forecast.Count > 0
            ? $"{forecast.Min(f => Math.Round(f.TempLowC))}–{forecast.Max(f => Math.Round(f.TempHighC))}°C" + (forecast.Any(f => f.PrecipChance >= 0.5) ? ", rain likely on some days" : "") + "."
            : $"{seasonal.Summary}. {seasonal.Assumption}";

        var keep = t.Entries.Where(e => e.Pinned || e.Manual || e.Packed).ToList();
        var pinnedIds = keep.Where(e => e.Pinned && e.GarmentId != null).Select(e => e.GarmentId!.Value).Distinct().ToList();
        var (wardrobe, profile, history, dismissed) = await outfits.ContextAsync();

        var events = PlanEvents(t, days);
        var newEntries = new List<TripEntry>();
        var used = new Dictionary<Guid, int>();
        var seed = 0;
        foreach (var (day, occasion, label) in events)
        {
            var w = forecast.ElementAtOrDefault(day - 1) ?? seasonal;
            var locked = pinnedIds.Where(pid => wardrobe.Any(g => g.Id == pid && Slots.ForCategory(g.Category) is "outerwear" or "shoes")).ToList();
            // Reuse pieces across looks, but don't put the same top on two days in a row.
            var yesterday = newEntries.Where(e => e.Day == day - 1 && e.GarmentId != null).Select(e => e.GarmentId!.Value)
                .Where(gid => wardrobe.FirstOrDefault(g => g.Id == gid) is { } g && Slots.ForCategory(g.Category) is "top" or "dress").ToHashSet();
            var look = StyleEngine.Suggest(wardrobe, new StyleRequest(occasion, w, locked, seed++, 1, yesterday), profile, history, dismissed).FirstOrDefault();
            if (look is null || look.Pieces.Count == 0) continue;
            foreach (var piece in look.Pieces)
            {
                used[piece.GarmentId] = used.GetValueOrDefault(piece.GarmentId) + 1;
                newEntries.Add(new TripEntry { Kind = "outfit", Label = piece.Name, GarmentId = piece.GarmentId, Day = day, Event = label });
            }
        }

        var checklist = new List<string> { "Toiletries", "Phone charger", "Medications", "Underwear", "Socks", "Sleepwear" };
        if (t.Activities.Contains("beach")) checklist.AddRange(["Swimwear", "Sunscreen"]);
        if (t.Activities.Contains("gym") || t.Activities.Contains("hiking")) checklist.Add("Workout clothes");
        if (t.Activities.Contains("business meetings")) checklist.Add("Laptop and charger");
        if (forecast.Any(f => f.PrecipChance >= 0.5) || (forecast.Count == 0 && seasonal.PrecipChance >= 0.5)) checklist.Add("Umbrella");

        var keptLabels = keep.Select(k => k.Label).ToHashSet(StringComparer.OrdinalIgnoreCase);
        t.Entries = keep
            .Concat(newEntries.Where(n => !keep.Any(k => k.GarmentId == n.GarmentId && k.Day == n.Day)))
            .Concat(checklist.Where(c => !keptLabels.Contains(c)).Select(c => new TripEntry { Kind = "checklist", Label = c }))
            .ToList();

        // Packing list: one line per unique garment, alongside the day-by-day plan.
        foreach (var gid in used.Keys.Concat(pinnedIds).Distinct())
        {
            if (t.Entries.Any(e => e.Kind == "garment" && e.GarmentId == gid)) continue;
            var g = wardrobe.FirstOrDefault(x => x.Id == gid);
            if (g is null) continue;
            t.Entries.Add(new TripEntry { Kind = "garment", Label = g.Name, GarmentId = gid, Pinned = pinnedIds.Contains(gid) });
        }

        t.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return t;
    }

    private static List<(int Day, string Occasion, string Label)> PlanEvents(Trip t, int days)
    {
        var events = new List<(int, string, string)>();
        var wearDays = t.Laundry ? Math.Min(days, 4) : days;
        for (var day = 1; day <= days; day++)
        {
            var baseOccasion = t.Activities.Contains("business meetings") ? "business" : t.Activities.Contains("hiking") ? "outdoor" : "casual";
            if (day == 1 || day == days) baseOccasion = baseOccasion == "business" && days <= 2 ? "business" : "travel";
            if (day <= wearDays || !t.Laundry) events.Add((day, baseOccasion, day == 1 ? "Travel day" : day == days ? "Heading home" : "Daytime"));
        }
        var middle = Math.Max(1, days / 2 + (days > 2 ? 1 : 0));
        if (t.Activities.Contains("wedding"))
            events.Add((middle, t.DressCode is "black tie" ? "formal" : "wedding", "Wedding"));
        if (t.Activities.Contains("dinner out"))
            events.Add((Math.Min(days, Math.Max(1, middle - 1)), "dinner-party", "Dinner out"));
        return events;
    }

    public async Task<Trip> AddEntryAsync(Guid id, TripEntryInput input)
    {
        var t = await FindAsync(id);
        string label = input.Label?.Trim() ?? "";
        if (input.GarmentId is { } gid)
        {
            var g = await db.Garments.FirstOrDefaultAsync(x => x.Id == gid) ?? throw new ServiceException("That garment isn't in your wardrobe.", 404);
            label = g.Name;
        }
        if (label.Length == 0) throw new ServiceException("Add a label or choose a garment.");
        t.Entries.Add(new TripEntry
        {
            Kind = input.GarmentId is null ? (input.Kind ?? "checklist") : (input.Day is null ? "garment" : "outfit"),
            Label = label,
            GarmentId = input.GarmentId,
            Day = input.Day,
            Event = input.Event,
            Manual = true,
            Pinned = input.GarmentId is not null,
        });
        t.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return t;
    }

    public async Task<Trip> UpdateEntryAsync(Guid id, Guid entryId, bool? packed, bool? pinned, Guid? substitute)
    {
        var t = await FindAsync(id);
        var e = t.Entries.FirstOrDefault(x => x.Id == entryId) ?? throw new ServiceException("That item isn't on this list.", 404);
        if (packed is bool p) e.Packed = p;
        if (pinned is bool pin) e.Pinned = pin;
        if (substitute is { } sid)
        {
            var g = await db.Garments.FirstOrDefaultAsync(x => x.Id == sid) ?? throw new ServiceException("That garment isn't in your wardrobe.", 404);
            e.GarmentId = g.Id;
            e.Label = g.Name;
            e.Pinned = true;
        }
        t.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return t;
    }

    public async Task<Trip> RemoveEntryAsync(Guid id, Guid entryId)
    {
        var t = await FindAsync(id);
        t.Entries.RemoveAll(e => e.Id == entryId);
        t.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return t;
    }

    public async Task DeleteAsync(Guid id)
    {
        var t = await FindAsync(id);
        db.Trips.Remove(t);
        await db.Shares.Where(s => s.ResourceType == "trip" && s.ResourceId == id).ExecuteDeleteAsync();
        await db.SaveChangesAsync();
    }

    private async Task SaveAsync()
    {
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ServiceException("This trip changed on another device. Reload first.", 409);
        }
    }
}

public static class TripEndpoints
{
    public static void MapTripEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api/trips").RequireAuthorization(Auth.Policy);
        api.MapGet("", (TripService s) => s.ListAsync());
        api.MapGet("/{id:guid}", (Guid id, TripService s) => s.GetAsync(id));
        api.MapPost("", async (TripInput input, TripService s) => Results.Ok(await s.GetAsync(Guid.Empty, await s.CreateAsync(input))));
        api.MapPatch("/{id:guid}", async (Guid id, TripInput input, TripService s) => Results.Ok(await s.GetAsync(id, await s.UpdateAsync(id, input))));
        api.MapPost("/{id:guid}/generate", async (Guid id, TripService s) => Results.Ok(await s.GetAsync(id, await s.GenerateAsync(id))));
        api.MapPost("/{id:guid}/entries", async (Guid id, TripEntryInput input, TripService s) => Results.Ok(await s.GetAsync(id, await s.AddEntryAsync(id, input))));
        api.MapPatch("/{id:guid}/entries/{entryId:guid}", async (Guid id, Guid entryId, EntryPatch input, TripService s) =>
            Results.Ok(await s.GetAsync(id, await s.UpdateEntryAsync(id, entryId, input.Packed, input.Pinned, input.SubstituteGarmentId))));
        api.MapDelete("/{id:guid}/entries/{entryId:guid}", async (Guid id, Guid entryId, TripService s) => Results.Ok(await s.GetAsync(id, await s.RemoveEntryAsync(id, entryId))));
        api.MapDelete("/{id:guid}", async (Guid id, TripService s) => { await s.DeleteAsync(id); return Results.NoContent(); });
    }

    public sealed record EntryPatch(bool? Packed, bool? Pinned, Guid? SubstituteGarmentId);
}
