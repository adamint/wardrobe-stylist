using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Cloakroom.Api;

public sealed record OrderItem(string Name, string? ProductUrl, string? ImageUrl, string? Size, string? Color, decimal? Price, string? Currency, int? Quantity);
public sealed record OrderInput(string Retailer, string? OrderDate, string? OrderNumber, List<OrderItem> Items, string RequestId);
public sealed record ImportedGarment(Guid Id, string Name, string Link, bool Duplicate);
public sealed record ListingFindRequest(string? ProductUrl, string? RequestId, bool? AllowWebSearch);
public sealed record ListingUseRequest(Guid? AssetId);
public sealed record FromLinksRequest(List<string>? Links, string? RequestId, string? Size = null);
// The lookup job that was queued or already waiting. Null when nothing was queued, for example while the brand is asked for.
public sealed record ListingLookup(Guid? Id);

// Shop listings for garments: finding them, choosing between the shop's photos and the person's own,
// and adding garments from product links or an old order. Nothing here calls out to other sites; the worker does that.
public sealed class ListingService(CloakroomDb db, CurrentAccount current, GarmentService garments, LinkBuilder links, IOptions<WebIqOptions> webIq)
{
    public const int MaxLinks = 10;
    public const int MaxOrderItems = 30;
    private const int MaxRequestId = 80;

    public async Task<ListingLookup> FindAsync(Guid id, string? productUrl, string? requestId, bool allowWebSearch = false, CancellationToken ct = default)
    {
        var g = await garments.FindAsync(id);
        if (requestId is { Length: > MaxRequestId }) throw new ServiceException("The request id is too long.");
        if (!string.IsNullOrWhiteSpace(requestId) && await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.OwnerId == current.Id && j.RequestId == requestId) is { } prior)
        {
            if (prior.GarmentId != id) throw new ServiceException("That request id was already used for something else.", 409);
            return new ListingLookup(prior.Id);
        }

        var pending = await db.Jobs.AsNoTracking()
            .Where(j => j.GarmentId == id && (j.Kind == "listing" || j.Kind == "listing-web") && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
            .FirstOrDefaultAsync();
        // A plain lookup already on its way doesn't cover an explicit request for the web search.
        if (pending is not null && string.IsNullOrWhiteSpace(productUrl) && (!allowWebSearch || pending.Kind == "listing-web")) return new ListingLookup(pending.Id);
        if (pending is not null) throw new ServiceException("Still looking for the last link. Try again in a moment.", 409);

        await garments.EnforceLimitsAsync(ct);
        var web = false;
        if (!string.IsNullOrWhiteSpace(productUrl))
        {
            if (!SafeFetch.IsWebUrl(productUrl.Trim(), out var uri) || productUrl.Length > 1000) throw new ServiceException("Paste a full product link starting with https://.");
            await garments.ConfirmLinkAsync(g, uri.ToString(), "From your link.");
        }
        else
        {
            await garments.ExpireSearchResultsAsync(id);
            if (allowWebSearch)
            {
                if (!webIq.Value.Enabled) throw new ServiceException("Web search isn't set up here. Paste a link instead.", 409);
                if (string.IsNullOrWhiteSpace(g.Brand))
                {
                    // The web search needs a brand. Ask for it rather than spending a search on a guess.
                    g.PendingQuestion = Listings.BrandQuestion;
                    g.PendingOptions = [Listings.LinkOption, Listings.SkipOption];
                    g.ListingStatus = "question";
                    g.ListingNote = null;
                    g.UpdatedAt = DateTimeOffset.UtcNow;
                    await SaveAsync();
                    await garments.RemoveStaleCandidatePhotosAsync(id);
                    return new ListingLookup(null);
                }
                // "Find it again" with web search allows one more paid search for the same details.
                g.WebSearchKey = null;
                web = true;
            }
            if (Listings.IsListingQuestion(g.PendingQuestion)) { g.PendingQuestion = null; g.PendingOptions = []; }
        }

        var job = await garments.QueueListingAsync(g, string.IsNullOrWhiteSpace(requestId) ? null : requestId, web);
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        await garments.RemoveStaleCandidatePhotosAsync(id);
        if (job is not null) await garments.EnqueueAsync(job);
        return new ListingLookup(job?.Id);
    }

    public async Task<Garment> UseListingPhotoAsync(Guid id, Guid? assetId)
    {
        var g = await garments.FindAsync(id);
        var photos = await db.Media.Where(m => m.GarmentId == id && m.Kind == "listing").OrderBy(m => m.CreatedAt).Select(m => m.Id).ToListAsync();
        if (assetId is { } chosen && !photos.Contains(chosen)) throw new ServiceException("That shop photo isn't on this garment.", 404);
        if (photos.Count == 0) throw new ServiceException("There are no shop photos yet. Find the listing first.", 409);
        g.ListingAssetId = assetId ?? (g.ListingAssetId is { } kept && photos.Contains(kept) ? kept : photos[0]);
        g.ImageSource = "listing";
        await GarmentDisplay.ApplyAsync(db, g);
        // The shop photo shows right away; its cutout replaces it once it passes the checks.
        var cutout = await ShopCutout.QueueAsync(db, g);
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        if (cutout is not null) await garments.EnqueueAsync(cutout);
        return g;
    }

    public async Task<Garment> UseMyPhotoAsync(Guid id)
    {
        var g = await garments.FindAsync(id);
        if (g.OriginalAssetId is null) throw new ServiceException("There's no photo of yours on this garment yet.", 409);
        g.ImageSource = "photo";
        await GarmentDisplay.ApplyAsync(db, g);
        g.UpdatedAt = DateTimeOffset.UtcNow;
        await SaveAsync();
        return g;
    }

    // A size or color is what the person owns, so it only goes with a single link. It's set on the new draft before
    // its listing lookup runs, so the lookup picks that colorway's photos, and another color of a piece already here is a new piece.
    public async Task<List<ImportedGarment>> CreateFromLinksAsync(List<string>? input, string? requestId, CancellationToken ct = default,
        string? size = null, string? color = null)
    {
        ValidateRequestId(requestId);
        var replay = await ReplayAsync(requestId!);
        if (replay is not null) return replay;

        var urls = (input ?? []).Select(l => l?.Trim()).Where(l => !string.IsNullOrEmpty(l)).ToList();
        if (urls.Count == 0) throw new ServiceException("Add at least one product link.");
        if (urls.Count > MaxLinks) throw new ServiceException($"Add up to {MaxLinks} links at a time.");
        if (size?.Trim().Length > GarmentLimits.Size) throw new ServiceException($"Sizes are up to {GarmentLimits.Size} characters.");
        if (color?.Trim().Length > 60) throw new ServiceException("Keep the color under 60 characters.");
        var ownSize = urls.Count == 1 && !string.IsNullOrWhiteSpace(size) ? size.Trim() : null;
        var ownColor = urls.Count == 1 && !string.IsNullOrWhiteSpace(color) ? color.Trim().ToLowerInvariant() : null;
        var parsed = new List<Uri>();
        foreach (var url in urls)
        {
            if (url!.Length > 1000 || !SafeFetch.IsWebUrl(url, out var uri)) throw new ServiceException($"This isn't a product link: {Listings.Clip(url, 80)}");
            parsed.Add(uri);
        }

        await garments.EnforceLimitsAsync(ct);
        var keys = await KeysAsync();
        var plan = new List<(Garment Garment, string? Url, bool Duplicate)>();
        foreach (var uri in parsed)
        {
            var url = uri.ToString();
            var host = Listings.HostOf(url) ?? "";
            var name = Listings.NameFromUrl(url) ?? host;
            if (Listings.FindDuplicate(keys, host, name, ownSize, url, ownColor) is { } existing)
            {
                plan.Add((await ExistingAsync(existing), url, true));
                continue;
            }
            var g = NewDraft(name, Listings.CategoryFromText(name));
            g.Size = ownSize;
            if (ownSize is not null) g.ConfirmedFields.Add("size");
            g.Color = ownColor;
            if (ownColor is not null) g.ConfirmedFields.Add("color");
            db.Garments.Add(g);
            db.Evidence.Add(new Evidence { OwnerId = current.Id, GarmentId = g.Id, Kind = "url", Url = url, Retailer = Listings.Clip(host, 100), Status = "confirmed", Notes = "Link you gave." });
            g.MatchStatus = "confirmed";
            g.RetailerUrl = url;
            g.MatchReason = "From your link.";
            keys.Add(new GarmentKey(g.Id, g.Name, ownSize, [Listings.NormalizeUrl(url)!], [host], ownColor));
            plan.Add((g, url, false));
        }
        return await CommitAsync(requestId!, plan);
    }

    public async Task<List<ImportedGarment>> ImportOrderAsync(OrderInput order, CancellationToken ct = default)
    {
        ValidateRequestId(order.RequestId);
        var replay = await ReplayAsync(order.RequestId);
        if (replay is not null) return replay;

        var retailer = order.Retailer?.Trim();
        if (string.IsNullOrEmpty(retailer)) throw new ServiceException("Say which shop the order is from.");
        if (retailer.Length > 100) throw new ServiceException("The shop name is too long.");
        var items = order.Items ?? [];
        if (items.Count == 0) throw new ServiceException("Add at least one item from the order.");
        if (items.Count > MaxOrderItems) throw new ServiceException($"Add up to {MaxOrderItems} items at a time.");
        DateOnly? orderDate = null;
        if (!string.IsNullOrWhiteSpace(order.OrderDate))
        {
            if (DateOnly.TryParse(order.OrderDate.Trim(), CultureInfo.InvariantCulture, out var d)) orderDate = d;
            else if (DateTimeOffset.TryParse(order.OrderDate.Trim(), CultureInfo.InvariantCulture, out var dt)) orderDate = DateOnly.FromDateTime(dt.Date);
            else throw new ServiceException("Give the order date like 2024-03-18.");
        }
        foreach (var item in items)
        {
            if (string.IsNullOrWhiteSpace(item.Name)) throw new ServiceException("Every item needs a name.");
            if (item.Name.Length > 200) throw new ServiceException("An item name is too long.");
            if (!string.IsNullOrWhiteSpace(item.ProductUrl) && (item.ProductUrl.Length > 1000 || !SafeFetch.IsWebUrl(item.ProductUrl.Trim(), out _)))
                throw new ServiceException($"This isn't a product link: {Listings.Clip(item.ProductUrl, 80)}");
            if (!string.IsNullOrWhiteSpace(item.ImageUrl) && (item.ImageUrl.Length > 1000 || !SafeFetch.IsWebUrl(item.ImageUrl.Trim(), out _)))
                throw new ServiceException($"This isn't a picture link: {Listings.Clip(item.ImageUrl, 80)}");
        }

        await garments.EnforceLimitsAsync(ct);
        var keys = await KeysAsync();
        var plan = new List<(Garment Garment, string? Url, bool Duplicate)>();
        foreach (var item in items)
        {
            var name = item.Name.Trim();
            var size = Listings.Clip(item.Size?.Trim(), 40);
            var color = Listings.Clip(item.Color?.Trim().ToLowerInvariant(), 60);
            var productUrl = string.IsNullOrWhiteSpace(item.ProductUrl) ? null : new Uri(item.ProductUrl.Trim()).ToString();
            var imageUrl = string.IsNullOrWhiteSpace(item.ImageUrl) ? null : new Uri(item.ImageUrl.Trim()).ToString();
            if (Listings.FindDuplicate(keys, retailer, name, size, productUrl, color) is { } existing)
            {
                plan.Add((await ExistingAsync(existing), productUrl, true));
                continue;
            }

            var g = NewDraft(name, Listings.CategoryFromText(name));
            g.Size = size;
            if (size is not null) g.ConfirmedFields.Add("size");
            g.Color = color;
            if (color is not null) g.ConfirmedFields.Add("color");
            db.Garments.Add(g);

            var details = new List<string>();
            if (!string.IsNullOrWhiteSpace(order.OrderNumber)) details.Add($"Order {order.OrderNumber.Trim()}");
            if (orderDate is { } od) details.Add(string.Create(CultureInfo.InvariantCulture, $"ordered {od:d MMMM yyyy}"));
            if (item.Quantity is > 1) details.Add($"quantity {item.Quantity}");
            db.Evidence.Add(new Evidence
            {
                OwnerId = current.Id, GarmentId = g.Id, Kind = "note", Status = "confirmed", Retailer = retailer, OrderDate = orderDate,
                Size = size, Color = color, Price = Listings.FormatPrice(item.Price, item.Currency), ImageUrl = imageUrl, Title = Listings.Clip(name, 300),
                Notes = Listings.Clip(details.Count == 0 ? $"From a {retailer} order." : $"From a {retailer} order: {string.Join(", ", details)}.", 1000),
            });
            if (productUrl is not null)
            {
                db.Evidence.Add(new Evidence { OwnerId = current.Id, GarmentId = g.Id, Kind = "url", Url = productUrl, Retailer = retailer, Title = Listings.Clip(name, 300), Status = "confirmed", Notes = "Link from the order." });
                g.MatchStatus = "confirmed";
                g.RetailerUrl = productUrl;
                g.RetailerTitle = Listings.Clip(name, 300);
                g.MatchReason = "From the order.";
            }
            keys.Add(new GarmentKey(g.Id, g.Name, size, productUrl is null ? [] : [Listings.NormalizeUrl(productUrl)!], [retailer.ToLowerInvariant()], color));
            plan.Add((g, productUrl, false));
        }
        return await CommitAsync(order.RequestId, plan);
    }

    private Garment NewDraft(string name, string? category)
    {
        var g = new Garment
        {
            OwnerId = current.Id,
            Name = Listings.Clip(name, 200)!,
            Category = category ?? "unknown",
            Status = GarmentStatus.Draft,
        };
        g.ConfirmedFields.Add("name");
        return g;
    }

    // One job per item, keyed "<requestId>#<n>": a listing lookup for new garments, a finished marker for duplicates.
    // That makes the whole request replayable from its jobs, with no extra table.
    private async Task<List<ImportedGarment>> CommitAsync(string requestId, List<(Garment Garment, string? Url, bool Duplicate)> plan)
    {
        var jobs = new List<Job>();
        for (var i = 0; i < plan.Count; i++)
        {
            var (g, _, duplicate) = plan[i];
            var job = new Job { OwnerId = current.Id, Kind = duplicate ? "import" : "listing", GarmentId = g.Id, RequestId = $"{requestId}#{i}" };
            if (duplicate)
            {
                job.Status = JobStatus.Succeeded;
                job.CompletedAt = DateTimeOffset.UtcNow;
            }
            else
            {
                g.ListingStatus = "searching";
                g.ListingNote = "Looking for the shop listing.";
            }
            db.Jobs.Add(job);
            jobs.Add(job);
        }
        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // The same request raced in twice. The first one's garments are the answer.
            db.ChangeTracker.Clear();
            return await ReplayAsync(requestId) ?? throw new ServiceException("Couldn't add those. Try again.", 409);
        }
        foreach (var job in jobs.Where(j => j.Kind == "listing")) await garments.EnqueueAsync(job);
        return plan.Select(p => new ImportedGarment(p.Garment.Id, p.Garment.Name, links.Garment(p.Garment.Id), p.Duplicate)).ToList();
    }

    // A duplicate can be a draft made earlier in the same batch, which isn't saved yet.
    private async Task<Garment> ExistingAsync(Guid id) =>
        db.Garments.Local.FirstOrDefault(g => g.Id == id) ?? await garments.FindAsync(id);

    // Exactly this request's item jobs: the id, "#", and the item number. "order" mustn't pick up "order#0#1" from a request called "order#0".
    internal static bool IsItemOf(string jobRequestId, string requestId) =>
        jobRequestId.Length > requestId.Length + 1 && jobRequestId.StartsWith(requestId + "#", StringComparison.Ordinal)
        && jobRequestId.AsSpan(requestId.Length + 1).IndexOfAnyExceptInRange('0', '9') < 0;

    private async Task<List<ImportedGarment>?> ReplayAsync(string requestId)
    {
        var prefix = requestId + "#";
        var jobs = (await db.Jobs.AsNoTracking().Where(j => j.OwnerId == current.Id && j.RequestId.StartsWith(prefix) && j.GarmentId != null).ToListAsync())
            .Where(j => IsItemOf(j.RequestId, requestId)).ToList();
        if (jobs.Count == 0) return null;
        var ids = jobs.Select(j => j.GarmentId!.Value).Distinct().ToList();
        var names = await db.Garments.AsNoTracking().Where(g => ids.Contains(g.Id)).ToDictionaryAsync(g => g.Id, g => g.Name);
        return jobs
            .Select(j => (job: j, index: int.TryParse(j.RequestId[prefix.Length..], out var n) ? n : int.MaxValue))
            .OrderBy(x => x.index)
            .Where(x => names.ContainsKey(x.job.GarmentId!.Value))
            .Select(x => new ImportedGarment(x.job.GarmentId!.Value, names[x.job.GarmentId!.Value], links.Garment(x.job.GarmentId!.Value), x.job.Kind == "import"))
            .ToList();
    }

    private async Task<List<GarmentKey>> KeysAsync()
    {
        var all = await db.Garments.AsNoTracking().Where(g => g.Status != GarmentStatus.Archived).ToListAsync();
        var evidence = (await db.Evidence.AsNoTracking().Where(e => e.Kind == "url" || e.Kind == "note").ToListAsync()).ToLookup(e => e.GarmentId);
        return all.Select(g => Listings.KeyFor(g, evidence[g.Id])).ToList();
    }

    private static void ValidateRequestId(string? requestId)
    {
        if (string.IsNullOrWhiteSpace(requestId)) throw new ServiceException("A request id is required.");
        if (requestId.Length > MaxRequestId) throw new ServiceException("The request id is too long.");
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
}

public static class ListingEndpoints
{
    public static void MapListingEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization(Auth.Policy);

        api.MapPost("/garments/{id:guid}/listing/find", async (Guid id, ListingFindRequest? req, ListingService s, GarmentService g, CancellationToken ct) =>
        {
            var lookup = await s.FindAsync(id, req?.ProductUrl, req?.RequestId, req?.AllowWebSearch == true, ct);
            return Results.Ok(new { jobId = lookup.Id, garment = await g.DetailAsync(id) });
        });

        api.MapPost("/garments/{id:guid}/listing/use", async (Guid id, ListingUseRequest? req, ListingService s, GarmentService g) =>
        {
            await s.UseListingPhotoAsync(id, req?.AssetId);
            return Results.Ok(await g.DetailAsync(id));
        });

        api.MapPost("/garments/{id:guid}/listing/use-photo", async (Guid id, ListingService s, GarmentService g) =>
        {
            await s.UseMyPhotoAsync(id);
            return Results.Ok(await g.DetailAsync(id));
        });

        api.MapPost("/garments/from-links", async (FromLinksRequest req, ListingService s, CancellationToken ct) =>
        {
            // A size applies to a single new piece only. A replayed request returns what it made, without putting back a size edited since.
            var made = await s.CreateFromLinksAsync(req.Links, req.RequestId, ct, req.Size);
            return Results.Ok(new { garments = made });
        });

        api.MapPost("/orders/import", async (OrderInput req, ListingService s, CancellationToken ct) =>
            Results.Ok(new { garments = await s.ImportOrderAsync(req, ct) }));
    }
}
