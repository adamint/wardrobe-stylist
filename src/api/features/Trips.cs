using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Api;

public sealed record TripInput(
    string? Name, string? Destination, DateOnly? StartDate, DateOnly? EndDate, List<string>? Activities,
    string? DressCode, string? Walking, string? Luggage, bool? Laundry, int? ExpectedVersion,
    List<StopInput>? Stops = null, string? RequestId = null);

// A place picked from the search arrives with its label, coordinates and time zone. Typed text is looked up on save.
public sealed record StopInput(string? Place, int? Days, List<string>? Activities,
    string? Label = null, double? Latitude = null, double? Longitude = null, string? TimeZone = null);

public sealed record TripEntryInput(string? Label, Guid? GarmentId, int? Day, string? Event, string? Kind);

public sealed class TripService(CloakroomDb db, CurrentAccount current, OutfitService outfits, WeatherService weather, LinkBuilder links)
{
    public static readonly string[] ActivityOptions =
        ["business meetings", "wedding", "dinners out", "sightseeing", "nights out", "hiking", "running", "gym", "swimming or beach", "skiing", "cycling", "yoga", "tennis", "climbing", "dancing"];

    // Guided packing asks one question at a time, picking the next one from what's still unknown.
    public static object? NextQuestion(Trip t)
    {
        if (t.Stops.Count == 0)
            return new { field = "stops", question = "Where are you going, and how many days in each place?", kind = "stops" };
        if (t.StartDate == default) return new { field = "startDate", question = "What day do you leave?", kind = "date" };
        for (var i = 0; i < t.Stops.Count; i++)
        {
            if (t.Stops[i].Activities.Count == 0)
                return new { field = "activities", stop = i, question = $"What are you doing in {t.Stops[i].Place}?", kind = "multi", options = ActivityOptions };
        }
        if (NeedsDressCode(t) && t.DressCode is null)
            return new
            {
                field = "dressCode",
                question = t.Activities.Contains("wedding") ? "What's the dress code for the wedding?" : "How dressed up do you need to be?",
                kind = "choice",
                options = new[] { "casual", "smart casual", "business", "cocktail", "black tie" },
            };
        if (t.Walking is null) return new { field = "walking", question = "How much walking?", kind = "choice", options = new[] { "a little", "some", "lots" } };
        if (t.Luggage is null) return new { field = "luggage", question = "What are you packing into?", kind = "choice", options = new[] { "backpack", "carry-on", "checked bag" } };
        if (t.Stops.Sum(x => x.Days) >= 5 && t.Laundry is null && !t.Entries.Any())
            return new { field = "laundry", question = "Can you do laundry while you're away?", kind = "boolean" };
        return null;
    }

    private static bool NeedsDressCode(Trip t) =>
        t.Activities.Any(a => a is "wedding" or "business meetings" or "dinner out" or "dinners out" or "nights out");

    public async Task<object> ListAsync()
    {
        var trips = await db.Trips.AsNoTracking().OrderBy(t => t.StartDate).ToListAsync();
        var deleted = (await db.Garments.IgnoreQueryFilters([QueryFilters.Deleted]).AsNoTracking().Where(g => g.DeletedAt != null).Select(g => g.Id).ToListAsync()).ToHashSet();
        bool Counts(TripEntry e) => Packable(e) && !(e.GarmentId is { } gid && deleted.Contains(gid));
        return trips.Select(t => new
        {
            t.Id, t.Name, t.Destination, t.StartDate, t.EndDate,
            total = t.Entries.Count(Counts),
            packed = t.Entries.Count(e => Counts(e) && e.Packed),
            link = links.Trip(t.Id),
        });
    }

    // Day-by-day outfit rows are the plan; the pack list is one line per garment plus the checklist.
    public static bool Packable(TripEntry e) => e.Kind != "outfit";

    // Keep one pack-list line for every garment the plan uses, and drop suggested lines the plan no longer needs.
    private static void SyncPackList(Trip t, IReadOnlyDictionary<Guid, string>? names = null)
    {
        var planned = t.Entries.Where(e => e.Kind == "outfit" && e.GarmentId != null).Select(e => e.GarmentId!.Value).ToHashSet();
        t.Entries.RemoveAll(e => e.Kind == "garment" && e.GarmentId is { } gid && !planned.Contains(gid) && !e.Manual && !e.Packed && !e.Pinned);
        foreach (var outfit in t.Entries.Where(e => e.Kind == "outfit" && e.GarmentId != null).GroupBy(e => e.GarmentId!.Value).Select(g => g.First()).ToList())
        {
            if (t.Entries.Any(e => e.Kind == "garment" && e.GarmentId == outfit.GarmentId)) continue;
            t.Entries.Add(new TripEntry { Kind = "garment", Label = names?.GetValueOrDefault(outfit.GarmentId!.Value) ?? outfit.Label, GarmentId = outfit.GarmentId });
        }
        PackingLists.Dedupe(t);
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

    // `garments` holds every piece the trip uses that isn't in Recently deleted. Lines for a deleted piece are left out
    // until it's restored.
    public object View(Trip t, Dictionary<Guid, Garment> garments) => View(t, garments, t.Entries.Where(e => e.GarmentId is not { } gid || garments.ContainsKey(gid)).ToList());

    private object View(Trip t, Dictionary<Guid, Garment> garments, List<TripEntry> shown) => new
    {
        t.Id, t.Name, t.Destination, t.StartDate, t.EndDate, t.Activities, t.DressCode, t.Walking, t.Luggage, t.Laundry,
        t.WeatherSummary,
        stops = t.Stops.Select(x => new { x.Place, x.Days, x.Activities, label = x.Label, timeZone = x.TimeZone, latitude = x.Latitude, longitude = x.Longitude }),
        days = t.Days.Select(d => new
        {
            d.Day, d.Date, d.Place, d.Summary, d.IsForecast,
            high = d.High, low = d.Low, precipChance = d.PrecipChance,
            label = TripWeather.Label(d.Date, d.IsForecast),
        }),
        nights = Math.Max(0, t.EndDate.DayNumber - t.StartDate.DayNumber),
        nextQuestion = NextQuestion(t),
        entries = shown.OrderBy(e => e.Day ?? 999).ThenBy(e => e.Kind == "missing" ? "outfit" : e.Kind).Select(e => new
        {
            e.Id, e.Kind, e.Label, e.GarmentId, e.Day, e.Event,
            e.Reason, e.Pinned, e.Manual, e.Packed,
            image = e.GarmentId is { } gid && garments.TryGetValue(gid, out var g) && (g.ThumbnailAssetId ?? g.DisplayAssetId) is { } a ? links.Media(a) : null,
            // A blazer is filed under outerwear but worn as a jacket, so it isn't labeled like the coat over it.
            slot = e.GarmentId is { } sid && garments.TryGetValue(sid, out var sg) ? (StyleEngine.IsTailoredJacket(sg) ? "jacket" : Slots.ForCategory(sg.Category)) : null,
        }),
        packed = shown.Count(e => Packable(e) && e.Packed),
        total = shown.Count(Packable),
        t.Version,
        link = links.Trip(t.Id),
    };

    public async Task<Trip> CreateAsync(TripInput input)
    {
        // A retried create returns the trip the first attempt made.
        var requestId = string.IsNullOrWhiteSpace(input.RequestId) ? null : input.RequestId.Trim();
        if (requestId?.Length > 100) throw new ServiceException("That request id is too long.");
        if (requestId is not null && await db.Trips.FirstOrDefaultAsync(x => x.OwnerId == current.Id && x.RequestId == requestId) is { } prior) return prior;

        var t = new Trip { OwnerId = current.Id, RequestId = requestId };
        Apply(t, input);
        await ResolveStopsAsync(t, new HashSet<string>());
        if (string.IsNullOrWhiteSpace(t.Name))
        {
            var places = t.Stops.Select(x => x.Place).ToList();
            t.Name = places.Count switch
            {
                0 => string.IsNullOrWhiteSpace(t.Destination) ? "New trip" : $"Trip to {t.Destination}",
                1 => $"Trip to {places[0]}",
                _ => $"Trip to {string.Join(", ", places[..^1])} and {places[^1]}",
            };
        }
        db.Trips.Add(t);
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException) when (requestId is not null)
        {
            // Two identical requests raced. The unique request id kept the first one.
            db.ChangeTracker.Clear();
            return await db.Trips.FirstOrDefaultAsync(x => x.OwnerId == current.Id && x.RequestId == requestId) ?? throw new ServiceException("Couldn't save the trip. Try again.", 409);
        }
        return t;
    }

    private static List<string> CleanActivities(IEnumerable<string>? values)
    {
        var list = (values ?? []).Select(a => a.Trim().ToLowerInvariant()).Where(a => a.Length > 0).Distinct().ToList();
        if (list.Any(a => a.Length > MaxActivityLength)) throw new ServiceException($"Keep each activity under {MaxActivityLength} characters.");
        return list.Take(20).ToList();
    }

    public const int MaxStops = 12;
    public const int MaxDaysPerStop = 60;
    public const int MaxActivityLength = 60;

    // Trips can be logged after the fact, but not decades either way.
    internal static string? CheckStartDate(DateOnly date, DateOnly today) =>
        date < today.AddYears(-5) || date > today.AddYears(3) ? "Pick a start date between five years ago and three years from now." : null;

    internal static void Validate(TripInput input, DateOnly today, DateOnly current = default)
    {
        if (input.Name?.Trim().Length > 200) throw new ServiceException("Keep the trip name under 200 characters.");
        if (input.Destination?.Trim().Length > 200) throw new ServiceException("Keep the place under 200 characters.");
        if (input.StartDate is { } start && start != current && CheckStartDate(start, today) is { } bad) throw new ServiceException(bad);
        if (input.StartDate is { } s && input.EndDate is { } e && e < s) throw new ServiceException("The end date can't be before the start date.");
        if (input.DressCode?.Trim().Length > 100) throw new ServiceException("Keep the dress code under 100 characters.");
        if (input.Walking?.Length > 40 || input.Luggage?.Length > 40) throw new ServiceException("Pick one of the listed options.");
        if (input.Stops is not { } stops) return;
        var named = stops.Where(x => !string.IsNullOrWhiteSpace(x.Place)).ToList();
        if (named.Count > MaxStops) throw new ServiceException($"A trip can have up to {MaxStops} places.");
        foreach (var x in named)
        {
            if (x.Place!.Trim().Length > 200) throw new ServiceException("Keep each place under 200 characters.");
            if (x.Days is { } d && (d < 1 || d > MaxDaysPerStop)) throw new ServiceException($"Each place needs 1 to {MaxDaysPerStop} days.");
            if ((x.Latitude is not null || x.Longitude is not null) && !PlaceQueries.ValidCoordinates(x.Latitude, x.Longitude))
                throw new ServiceException($"The location for {x.Place.Trim()} isn't valid. Pick it from the list again.");
        }
    }

    // Places typed rather than picked (older clients, ChatGPT) are looked up now, so a place that doesn't exist is caught
    // on save instead of showing typical weather later. Places already on the trip were checked when they were added.
    private async Task ResolveStopsAsync(Trip t, IReadOnlySet<string> known)
    {
        foreach (var stop in t.Stops.Where(x => x.Latitude is null && !known.Contains(x.Place)))
        {
            Place? place;
            try
            {
                place = await weather.GeocodeAsync(stop.Place);
            }
            catch (ServiceException)
            {
                // The search is down. Save anyway; the weather refresh looks the place up later.
                continue;
            }
            if (place is null) throw new ServiceException($"Couldn't find \"{stop.Place}\". Pick a place from the list.");
            (stop.Label, stop.Latitude, stop.Longitude, stop.TimeZone) = (place.Label, place.Latitude, place.Longitude, place.TimeZone);
        }
    }

    private static void Apply(Trip t, TripInput input)
    {
        Validate(input, DateOnly.FromDateTime(DateTime.UtcNow), t.StartDate);
        if (input.Name is { Length: > 0 }) t.Name = input.Name.Trim();
        if (input.StartDate is { } s) t.StartDate = s;

        if (input.Stops is not null)
        {
            var picked = new List<StopInput>();
            var stops = input.Stops.Where(x => !string.IsNullOrWhiteSpace(x.Place)).Select(x =>
            {
                picked.Add(x);
                return new TripStop
                {
                    Place = x.Place!.Trim(),
                    Days = Math.Clamp(x.Days ?? 1, 1, MaxDaysPerStop),
                    Activities = CleanActivities(x.Activities),
                };
            }).ToList();
            if (stops.Count == 0) throw new ServiceException("Add at least one place.");
            for (var i = 0; i < stops.Count; i++)
            {
                var stop = stops[i];
                var x = picked[i];
                if (PlaceQueries.ValidCoordinates(x.Latitude, x.Longitude))
                {
                    var label = string.IsNullOrWhiteSpace(x.Label) ? stop.Place : x.Label.Trim();
                    (stop.Label, stop.Latitude, stop.Longitude, stop.TimeZone) = (label.Length > 200 ? label[..200] : label, x.Latitude, x.Longitude, ReminderService.ValidZone(x.TimeZone));
                    continue;
                }
                // Keep each place's lookup so editing days doesn't geocode again.
                var old = t.Stops.FirstOrDefault(o => string.Equals(o.Place, stop.Place, StringComparison.OrdinalIgnoreCase));
                if (old is null) continue;
                (stop.Label, stop.Latitude, stop.Longitude, stop.TimeZone) = (old.Label, old.Latitude, old.Longitude, old.TimeZone);
            }
            t.Stops = stops;
        }
        else
        {
            // Older single-destination input: one stop spanning the dates.
            if (input.Destination is { Length: > 0 } destination && t.Stops.Count <= 1)
            {
                var stop = t.Stops.FirstOrDefault() ?? new TripStop();
                if (!string.Equals(stop.Place, destination.Trim(), StringComparison.OrdinalIgnoreCase)) (stop.Label, stop.Latitude, stop.Longitude, stop.TimeZone) = (null, null, null, null);
                stop.Place = destination.Trim();
                t.Stops = [stop];
            }
            if (input.Activities is not null) foreach (var stop in t.Stops) stop.Activities = CleanActivities(input.Activities);
            if (input.EndDate is { } end && t.Stops.Count == 1 && t.StartDate != default)
                t.Stops[0].Days = Math.Clamp(end.DayNumber - t.StartDate.DayNumber + 1, 1, 60);
        }

        if (t.Stops.Count > 0)
        {
            t.Destination = string.Join(" → ", t.Stops.Select(x => x.Place));
            if (t.StartDate != default) t.EndDate = t.StartDate.AddDays(t.Stops.Sum(x => x.Days) - 1);
            t.Activities = t.Stops.SelectMany(x => x.Activities).Distinct().ToList();
        }
        else if (input.Activities is not null)
        {
            t.Activities = CleanActivities(input.Activities);
        }
        if (input.EndDate is { } e && t.Stops.Count == 0) t.EndDate = e;
        if (t.EndDate < t.StartDate) t.EndDate = t.StartDate;
        // An empty dress code clears it, so the planner asks again rather than keeping the old one.
        if (input.DressCode is not null) t.DressCode = string.IsNullOrWhiteSpace(input.DressCode) ? null : input.DressCode.Trim().ToLowerInvariant();
        if (input.Walking is not null) t.Walking = input.Walking;
        if (input.Luggage is not null) t.Luggage = input.Luggage;
        if (input.Laundry is bool l) t.Laundry = l;
        t.UpdatedAt = DateTimeOffset.UtcNow;
    }

    public async Task<Trip> UpdateAsync(Guid id, TripInput input)
    {
        var t = await FindAsync(id);
        if (input.ExpectedVersion is int v && v != t.Version) throw new ServiceException("This trip changed on another device. Reload first.", 409);
        var known = t.Stops.Select(x => x.Place).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Apply(t, input);
        await ResolveStopsAsync(t, known);
        await SaveAsync();
        return t;
    }

    internal sealed record PlannedDay(int Day, DateOnly Date, TripStop Stop, int StopIndex, bool FirstAtStop, bool LastAtStop, WeatherContext Weather);
    // Rewear marks a day on a laundry trip that should be dressed from pieces already packed.
    internal sealed record PlannedEvent(PlannedDay Day, string Occasion, string Label, bool Activity, bool Rewear = false);

    // Regenerating keeps everything the person pinned, added by hand, or already packed.
    // Labels a regeneration mustn't add again. Compared without a quantity, so a kept "Socks ×5" stands in for "Socks".
    public static HashSet<string> KeptLabels(IEnumerable<TripEntry> keep) =>
        keep.Select(k => PackingLists.SplitLabel(k.Label).Label).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public async Task<Trip> GenerateAsync(Guid id)
    {
        var t = await FindAsync(id);
        if (t.Stops.Count == 0 && !string.IsNullOrWhiteSpace(t.Destination))
            t.Stops = [new TripStop { Place = t.Destination, Days = Math.Max(1, t.EndDate.DayNumber - t.StartDate.DayNumber + 1), Activities = t.Activities.ToList() }];
        if (t.Stops.Count == 0 || t.StartDate == default) throw new ServiceException("Add where you're going and when you leave first.");

        var days = await PlanDaysAsync(t);
        SetDays(t, days);

        var keep = t.Entries.Where(e => e.Pinned || e.Manual || e.Packed).ToList();
        var pinnedIds = keep.Where(e => e.Pinned && e.GarmentId != null).Select(e => e.GarmentId!.Value).Distinct().ToList();
        var (wardrobe, profile, history, dismissed) = await outfits.ContextAsync();

        var slotOf = wardrobe.ToDictionary(g => g.Id, g => Slots.ForCategory(g.Category));
        var events = PlanEvents(t, days);
        var primary = PrimaryEvents(events);
        var keptOutfits = keep.Where(k => k.Kind == "outfit" && k.Day != null && k.GarmentId != null).ToList();
        var tripLocks = pinnedIds.Where(pid => slotOf.GetValueOrDefault(pid) is "outerwear" or "shoes").ToList();

        var newEntries = new List<TripEntry>();
        var missing = new List<TripEntry>();
        var seed = 0;
        foreach (var ev in events)
        {
            // Pieces the person pinned for this exact look stay in it, so the generator fills only the other slots.
            var keptHere = keptOutfits.Where(k => k.Day == ev.Day.Day && SameEvent(k.Event, ev.Label, primary.GetValueOrDefault(ev.Day.Day))).Select(k => k.GarmentId!.Value);
            IReadOnlyList<Guid> locked = (ev.Activity ? keptHere : tripLocks.Concat(keptHere)).Distinct().ToList();
            // Reuse pieces across looks, but don't put the same top on two days in a row.
            var yesterday = newEntries.Concat(keptOutfits).Where(e => e.Day == ev.Day.Day - 1 && e.GarmentId != null).Select(e => e.GarmentId!.Value)
                .Where(gid => slotOf.GetValueOrDefault(gid) is "top" or "dress").ToHashSet();

            // Each day looks different where the wardrobe allows: yesterday's pieces sit out, tops rotate, and bottoms,
            // shoes and coats already in the bag come back so the case stays small.
            var plan = PlanSoFar(newEntries.Concat(keptOutfits), ev.Day.Day);

            Look? Pick(IReadOnlyList<Garment> from)
            {
                var look = StyleEngine.Suggest(from, new StyleRequest(ev.Occasion, ev.Day.Weather, locked, seed, 1, ev.Activity ? null : yesterday, Plan: plan, FitToPins: false), profile, history, dismissed).FirstOrDefault();
                // Rewearing yesterday's top beats leaving the day without one.
                if (look is not null && yesterday.Count > 0 && look.MissingSlots.Any(m => m is "top" or "dress"))
                    look = StyleEngine.Suggest(from, new StyleRequest(ev.Occasion, ev.Day.Weather, locked, seed, 1, Plan: plan, FitToPins: false), profile, history, dismissed).FirstOrDefault() ?? look;
                return look;
            }

            var look = Pick(wardrobe);
            if (ev.Rewear && look is not null)
            {
                // With laundry, later days are dressed from what's already in the bag. New pieces only when that can't cover every slot.
                var packed = newEntries.Concat(keptOutfits).Where(e => e.GarmentId != null).Select(e => e.GarmentId!.Value).Concat(pinnedIds).ToHashSet();
                var rewear = Pick(wardrobe.Where(g => packed.Contains(g.Id)).ToList());
                if (rewear is not null && rewear.MissingSlots.Count == 0 && look.Pieces.All(p => rewear.Pieces.Any(r => r.Slot == p.Slot))) look = rewear;
            }
            seed++;
            if (look is null) continue;
            foreach (var piece in look.Pieces)
                newEntries.Add(new TripEntry { Kind = "outfit", Label = piece.Name, GarmentId = piece.GarmentId, Day = ev.Day.Day, Event = ev.Label, Reason = string.IsNullOrEmpty(piece.Reason) ? null : piece.Reason });
            foreach (var item in look.MissingItems ?? [])
            {
                if (missing.Any(m => string.Equals(m.Label, item, StringComparison.OrdinalIgnoreCase))) continue;
                missing.Add(new TripEntry { Kind = "missing", Label = item, Day = ev.Day.Day, Event = ev.Label, Reason = $"For {ev.Label.ToLowerInvariant()} in {ev.Day.Stop.Place}. Nothing in your wardrobe is made for it yet." });
            }
        }

        var checklist = new List<string> { "Toiletries", "Phone charger", "Medications", "Underwear", "Socks", "Sleepwear" };
        var activityKeys = t.Activities.Select(Occasions.ActivityKey).OfType<string>().ToHashSet();
        if (activityKeys.Contains("swim")) checklist.AddRange(["Sunscreen", "Swim towel"]);
        if (activityKeys.Contains("hiking")) checklist.AddRange(["Water bottle", "Sunscreen"]);
        if (activityKeys.Contains("ski")) checklist.Add("Goggles");
        if (activityKeys.Contains("climbing")) checklist.Add("Harness and chalk");
        if (activityKeys.Overlaps(["running", "gym", "cycling", "tennis", "hiking"])) checklist.Add("Athletic socks");
        if (t.Activities.Contains("business meetings")) checklist.Add("Laptop and charger");
        if (days.Any(d => d.Weather.PrecipChance >= 0.5 && d.Weather.PrecipWord != "snow")) checklist.Add("Umbrella");

        var keptLabels = KeptLabels(keep);
        t.Entries = keep
            .Concat(WithoutKeptConflicts(keep, newEntries, slotOf, primary))
            .Concat(missing.Where(m => !keptLabels.Contains(m.Label)))
            .Concat(checklist.Distinct().Where(c => !keptLabels.Contains(c)).Select(c => new TripEntry { Kind = "checklist", Label = c }))
            .ToList();
        SyncPackList(t, wardrobe.ToDictionary(g => g.Id, g => g.Name));
        foreach (var e in t.Entries.Where(e => e.Kind == "garment" && e.GarmentId is { } gid && pinnedIds.Contains(gid))) e.Pinned = true;

        t.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return t;
    }

    private static void SetDays(Trip t, List<PlannedDay> days)
    {
        t.Days = days.Select(d => new TripDay
        {
            Day = d.Day, Date = d.Date, Place = d.Stop.Label ?? d.Stop.Place, Summary = d.Weather.Summary, IsForecast = d.Weather.IsForecast,
            High = Math.Round(d.Weather.TempHighC, 1), Low = Math.Round(d.Weather.TempLowC, 1), PrecipChance = Math.Round(d.Weather.PrecipChance, 2),
        }).ToList();
        t.WeatherSummary = Summarise(t, days);
        RefreshReasons(t);
    }

    // How often each piece has been planned so far, and what the day before wore.
    internal static StyleHistory PlanSoFar(IEnumerable<TripEntry> outfits, int day)
    {
        var worn = outfits.Where(e => e.Kind == "outfit" && e.GarmentId != null).ToList();
        return new StyleHistory(
            worn.GroupBy(e => e.GarmentId!.Value).ToDictionary(g => g.Key, g => g.Count()),
            worn.Where(e => e.Day == day - 1).Select(e => e.GarmentId!.Value).ToHashSet(),
            worn.GroupBy(e => (e.Day, e.Event)).SelectMany(g => StyleEngine.PairKeys(g.Select(e => e.GarmentId!.Value))).ToHashSet());
    }

    private static readonly System.Text.RegularExpressions.Regex TemperatureReason = new(@"(Warm for a |Breathable for a )-?\d+(° (?:high|day)\.)");

    // Outfit reasons name the day's high. When a forecast replaces typical weather the outfits stay, so their reasons
    // are brought up to date to match the temperature the day now shows.
    internal static void RefreshReasons(Trip t)
    {
        var highs = t.Days.Where(d => d.High is not null).ToDictionary(d => d.Day, d => WeatherContext.Fahrenheit(d.High!.Value));
        foreach (var e in t.Entries.Where(e => e.Kind == "outfit" && e.Reason is not null && e.Day is { } day && highs.ContainsKey(day)))
            e.Reason = TemperatureReason.Replace(e.Reason!, m => $"{m.Groups[1].Value}{highs[e.Day!.Value]}{m.Groups[2].Value}");
    }

    // Opening a trip swaps typical weather for a forecast once a day comes into range. Outfits aren't
    // regenerated, and a write from another device wins over this refresh.
    public async Task<object> OpenAsync(Guid id)
    {
        var t = await FindAsync(id);
        var refresh = TripWeather.NeedsRefresh(t, DateOnly.FromDateTime(DateTime.UtcNow));
        if (refresh) SetDays(t, await PlanDaysAsync(t));
        else refresh = await BackfillTimeZonesAsync(t) > 0;
        // Trips saved before duplicate lines were merged get tidied the next time they're opened.
        refresh |= PackingLists.Dedupe(t);
        if (refresh)
        {
            try
            {
                await db.SaveChangesAsync();
            }
            catch (DbUpdateConcurrencyException)
            {
                db.ChangeTracker.Clear();
                t = await FindAsync(id);
            }
        }
        return await GetAsync(id, t);
    }

    // A kept piece with no event belongs to the day's main look.
    internal static Dictionary<int, string> PrimaryEvents(IEnumerable<PlannedEvent> events) =>
        events.Where(e => !e.Activity).GroupBy(e => e.Day.Day).ToDictionary(g => g.Key, g => g.First().Label);

    private static bool SameEvent(string? kept, string? generated, string? primary) =>
        kept == generated || (kept is null && generated == primary);

    // A dress stands in for a top and bottoms, a suit for the bottoms, and neither goes with the other.
    private static bool SlotsClash(string? a, string? b) =>
        a is not null && b is not null && (a == b || Covers(a, b) || Covers(b, a));

    private static bool Covers(string whole, string part) =>
        (whole == "dress" && part is "top" or "bottom" or "suit") || (whole == "suit" && part is "bottom" or "dress");

    // Generated pieces never double up on what the person kept: not the same garment that day,
    // and not a second piece in a slot a kept piece already fills in the same look.
    internal static IEnumerable<TripEntry> WithoutKeptConflicts(
        IReadOnlyList<TripEntry> keep, IEnumerable<TripEntry> generated, IReadOnlyDictionary<Guid, string> slotOf, IReadOnlyDictionary<int, string> primary) =>
        generated.Where(n => !keep.Any(k =>
            k.Day == n.Day && (k.GarmentId == n.GarmentId
                || (k.Kind == "outfit" && n.Kind == "outfit" && n.Day is int day && SameEvent(k.Event, n.Event, primary.GetValueOrDefault(day))
                    && k.GarmentId is { } kg && n.GarmentId is { } ng && SlotsClash(slotOf.GetValueOrDefault(kg), slotOf.GetValueOrDefault(ng))))));

    // Stops saved before time zones were stored get one from their coordinates when the trip is opened, a few at a
    // time in parallel so opening stays quick. A failed lookup leaves the stop for next time.
    internal const int TimeZoneBackfillLimit = 3;

    internal async Task<int> BackfillTimeZonesAsync(Trip t)
    {
        var stops = t.Stops.Where(s => s.TimeZone is null && s.Latitude is not null && s.Longitude is not null).Take(TimeZoneBackfillLimit).ToList();
        var zones = await Task.WhenAll(stops.Select(s => weather.TimeZoneAtAsync(s.Latitude!.Value, s.Longitude!.Value)));
        var found = 0;
        for (var i = 0; i < stops.Count; i++)
        {
            if (zones[i] is null) continue;
            stops[i].TimeZone = zones[i];
            found++;
        }
        return found;
    }

    // Each stop is looked up once, then gets its own forecast, or typical weather when it's too far out.
    private async Task<List<PlannedDay>> PlanDaysAsync(Trip t)
    {
        var days = new List<PlannedDay>();
        var dayNumber = 1;
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        for (var i = 0; i < t.Stops.Count; i++)
        {
            var stop = t.Stops[i];
            // Stops looked up before time zones were stored get theirs on the next refresh, keeping their coordinates.
            if (stop.TimeZone is null && stop.Latitude is { } knownLat && stop.Longitude is { } knownLon)
                stop.TimeZone = await weather.TimeZoneAtAsync(knownLat, knownLon);
            else if (stop.Latitude is null)
            {
                try
                {
                    if (await weather.GeocodeAsync(stop.Place) is { } place)
                    {
                        if (stop.Latitude is null) (stop.Label, stop.Latitude, stop.Longitude) = (place.Label, place.Latitude, place.Longitude);
                        stop.TimeZone = place.TimeZone;
                    }
                }
                catch (ServiceException) { }
            }
            var start = t.StartDate.AddDays(dayNumber - 1);
            var forecast = stop.Latitude is { } lat && stop.Longitude is { } lon
                ? await weather.ForecastAsync(lat, lon, start, start.AddDays(stop.Days - 1))
                : [];
            // Days the forecast doesn't reach get this place's typical weather from last year's records, in one call per stop.
            var end = start.AddDays(stop.Days - 1);
            var climate = stop.Latitude is { } cLat && stop.Longitude is { } cLon && forecast.Count < stop.Days
                ? await weather.ClimateAsync(cLat, cLon, start.AddDays(forecast.Count), end, $"Typical weather for {stop.Label ?? stop.Place} at this time of year, from last year's records.")
                : null;
            for (var d = 0; d < stop.Days; d++, dayNumber++)
            {
                var date = start.AddDays(d);
                var w = forecast.ElementAtOrDefault(d) ?? climate?.GetValueOrDefault(date) ?? WeatherService.Seasonal(date, stop.Latitude,
                    stop.Latitude is null ? $"Couldn't look up {stop.Place}, so this uses typical weather for the season."
                    : TripWeather.InForecastRange(date, today) ? $"The forecast for {stop.Place} isn't available right now, so this uses typical weather for the season."
                    : "Beyond the forecast range, so this uses typical weather for the season.");
                days.Add(new PlannedDay(dayNumber, date, stop, i, d == 0, d == stop.Days - 1, w));
            }
        }
        return days;
    }

    private static string Summarise(Trip t, List<PlannedDay> days)
    {
        var parts = days.GroupBy(d => d.StopIndex).Select(g =>
        {
            var place = g.First().Stop.Place;
            var range = $"{WeatherContext.Fahrenheit(g.Min(d => d.Weather.TempLowC))}–{WeatherContext.Fahrenheit(g.Max(d => d.Weather.TempHighC))}°F";
            var wet = g.Where(d => d.Weather.PrecipChance >= 0.5).Select(d => d.Weather.PrecipWord).Distinct().ToList();
            var rain = wet.Count switch { 0 => "", 1 => $", {wet[0]} likely", _ => ", rain or snow likely" };
            return t.Stops.Count == 1 ? $"{range}{rain}" : $"{place}: {range}{rain}";
        });
        var note = days.Any(d => !d.Weather.IsForecast) ? " Days without a forecast use typical weather for the season, so refresh closer to the date." : "";
        return string.Join(" · ", parts) + "." + note;
    }

    internal static List<PlannedEvent> PlanEvents(Trip t, List<PlannedDay> days)
    {
        var events = new List<PlannedEvent>();
        var total = days.Count;
        var rewearAfter = t.Laundry == true ? 4 : int.MaxValue;
        foreach (var day in days)
        {
            var business = day.Stop.Activities.Contains("business meetings");
            var label = day.Day == 1 ? "Travel day" : day.Day == total ? "Heading home" : day.FirstAtStop ? $"Travel to {day.Stop.Place}" : "Daytime";
            var travel = day.Day == 1 || day.Day == total || day.FirstAtStop;
            var occasion = business && !(travel && total > 2) ? "business" : travel ? "travel" : "casual";
            // Every day gets a look. With laundry, days after the first few rewear what's already packed.
            events.Add(new PlannedEvent(day, occasion, label, false, Rewear: day.Day > rewearAfter));
        }

        foreach (var group in days.GroupBy(d => d.StopIndex))
        {
            var stopDays = group.ToList();
            var stop = stopDays[0].Stop;
            // Specialty activities go on the first full day at the stop.
            var activityDay = stopDays.Count > 1 ? stopDays[1] : stopDays[0];
            foreach (var key in stop.Activities.Select(Occasions.ActivityKey).OfType<string>().Distinct())
                events.Add(new PlannedEvent(activityDay, key, Occasions.Get(key).Label, true));

            var middle = stopDays[stopDays.Count / 2];
            if (stop.Activities.Contains("wedding"))
                events.Add(new PlannedEvent(middle, t.DressCode is "black tie" ? "formal" : "wedding", "Wedding", false));
            if (stop.Activities.Any(a => a is "dinner out" or "dinners out" or "nights out"))
                events.Add(new PlannedEvent(stopDays[stopDays.Count > 1 ? Math.Max(1, (stopDays.Count - 1) / 2) : 0], "dinner-party", "Dinner out", false));
        }
        return events.OrderBy(e => e.Day.Day).ToList();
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
        if (label.Length > 200) throw new ServiceException("Keep each item under 200 characters.");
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
        SyncPackList(t);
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
            SyncPackList(t);
        }
        t.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return t;
    }

    public async Task<Trip> RemoveEntryAsync(Guid id, Guid entryId)
    {
        var t = await FindAsync(id);
        t.Entries.RemoveAll(e => e.Id == entryId);
        SyncPackList(t);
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
        // Only the first load of the trip page asks for a weather refresh, so polling and reloads after edits don't refetch.
        api.MapGet("/{id:guid}", (Guid id, string? refresh, TripService s) => refresh == "weather" ? s.OpenAsync(id) : s.GetAsync(id));
        api.MapPost("", async (TripInput input, TripService s) => Results.Ok(await s.GetAsync(Guid.Empty, await s.CreateAsync(input))));
        api.MapPatch("/{id:guid}", async (Guid id, TripInput input, TripService s) => Results.Ok(await s.GetAsync(id, await s.UpdateAsync(id, input))));
        api.MapPost("/{id:guid}/generate", async (Guid id, TripService s) => Results.Ok(await s.GetAsync(id, await s.GenerateAsync(id))));
        api.MapPost("/{id:guid}/entries", async (Guid id, TripEntryInput input, TripService s) => Results.Ok(await s.GetAsync(id, await s.AddEntryAsync(id, input))));
        api.MapPatch("/{id:guid}/entries/{entryId:guid}", async (Guid id, Guid entryId, EntryPatch input, TripService s) =>
            Results.Ok(await s.GetAsync(id, await s.UpdateEntryAsync(id, entryId, input.Packed, input.Pinned, input.SubstituteGarmentId))));
        api.MapDelete("/{id:guid}/entries/{entryId:guid}", async (Guid id, Guid entryId, TripService s) => Results.Ok(await s.GetAsync(id, await s.RemoveEntryAsync(id, entryId))));
        api.MapDelete("/{id:guid}", async (Guid id, TripService s) => { await s.DeleteAsync(id); return Results.NoContent(); });
        app.MapGroup("/api").RequireAuthorization(Auth.Policy).MapPackingListEndpoints();
    }

    public sealed record EntryPatch(bool? Packed, bool? Pinned, Guid? SubstituteGarmentId);
}

// Open-Meteo forecasts reach 16 days, counting today. Further out, each day shows typical weather for its time of year.
public static class TripWeather
{
    public const int ForecastDays = 16;

    public static bool InForecastRange(DateOnly date, DateOnly today) => date >= today && date < today.AddDays(ForecastDays);

    public static bool NeedsRefresh(Trip t, DateOnly today) => t.Days.Any(d => (!d.IsForecast || d.High is null) && InForecastRange(d.Date, today));

    public static string Label(DateOnly date, bool isForecast)
    {
        if (isForecast) return "Forecast";
        var part = date.Day <= 10 ? "early" : date.Day <= 20 ? "mid" : "late";
        return $"Typical for {part} {date.ToString("MMMM", System.Globalization.CultureInfo.InvariantCulture)}";
    }
}
