using System.Text.Json;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

// Finds a garment's shop listing and keeps its photos. The order is fixed: links the person gave, the shop's own
// search, the Wayback Machine for pages that are gone, and only when the person asked for it, one capped web search.
public sealed partial class JobProcessor
{
    private const long MaxListingImageBytes = 10 * 1024 * 1024;
    private const double MatchThreshold = 0.35;
    private const string AlreadySearchedNote = "I already searched the web for this one. Press Find it again to search once more.";
    private const string AllowanceUsedNote = "The monthly web search allowance is used up. Paste a link, or try again next month.";
    private const string WebUnavailableNote = "Web search isn't available just now. Paste a link instead.";

    private async Task ListingAsync(Job job, CancellationToken ct)
    {
        await FindListingAsync(job, ct);
        if (job.GarmentId is { } id) await RemoveStaleCandidatePhotosAsync(id, ct);
    }

    // Reads the owned size's row from the page's size chart into the measurements the person hasn't entered. One text
    // call at most, and only values the chart states; their own values are never replaced.
    private async Task FillMeasurementsAsync(Garment g, string? chart, CancellationToken ct)
    {
        if (chart is null || string.IsNullOrWhiteSpace(g.Size)) return;
        var guide = GarmentMeasures.For(g.Category);
        var wanted = guide.Names.Where(n => !GarmentMeasures.Has(g.Measurements, n)).ToList();
        if (wanted.Count == 0 || !await AiAllowedAsync(g.OwnerId, ct)) return;
        string? answer;
        try
        {
            answer = await AskAiAsync(SizeChartReading.System,
                JsonSerializer.Serialize(SizeChartReading.Prompt(g.Category, g.Size.Trim(), guide, wanted, chart)), ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or KeyNotFoundException or InvalidOperationException
            || ex is TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogInformation(ex, "Couldn't read the size chart for garment {GarmentId}", g.Id);
            return;
        }
        var found = SizeChartReading.Parse(answer, wanted, chart);
        if (found.Count == 0) return;
        g.Measurements = [.. g.Measurements, .. found];
        logger.LogInformation("Filled {Count} measurements for garment {GarmentId} from its size chart", found.Count, g.Id);
    }

    private async Task RemoveStaleCandidatePhotosAsync(Guid garmentId, CancellationToken ct)
    {
        foreach (var asset in await Listings.StaleCandidateMediaAsync(db, garmentId, ct))
        {
            if (db.Entry(asset).State == EntityState.Added)
            {
                db.Entry(asset).State = EntityState.Detached;
                continue;
            }
            db.Media.Remove(asset);
            _deleteAfterCommit.Add(asset.BlobName);
        }
    }

    private async Task FindListingAsync(Job job, CancellationToken ct)
    {
        // Everything here talks to other sites, so the whole lookup gets a firm limit on top of each request's own timeout.
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(ct);
        bounded.CancelAfter(TimeSpan.FromSeconds(90));
        var token = bounded.Token;

        var g = await db.Garments.FirstOrDefaultAsync(x => x.Id == job.GarmentId, ct);
        if (g is null || g.Status == GarmentStatus.Archived) return;
        var evidence = await db.Evidence.Where(e => e.GarmentId == g.Id).ToListAsync(ct);

        var source = Listings.PickSource(g, evidence);
        string? note = null;
        if (source.PageUrl is not null || source.ImageUrl is not null)
        {
            try
            {
                if (await ApplyListingAsync(g, source, evidence, token)) return;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
            note = source.PageUrl is null
                ? "Couldn't download the order's photo."
                : "Couldn't read that page, and the web archive doesn't have a copy.";
        }
        if (source.AwaitingChoice)
        {
            // Several links the person gave are waiting for them to pick one.
            g.ListingStatus = "question";
            g.ListingNote = null;
            return;
        }

        var rejected = evidence.Where(e => e.Status is "rejected" or "expired").Select(e => Listings.NormalizeUrl(e.Url)).OfType<string>().ToHashSet();
        var target = Listings.Target(g, evidence);
        var found = new List<(ListingCandidate Candidate, double Score)>();
        if (target is not null)
        {
            try
            {
                var results = await listings.SearchSiteAsync(target.Host, ListingSearch.SiteQuery(g), token);
                found = results
                    .Where(c => Listings.NormalizeUrl(c.Url) is { } u && !rejected.Contains(u))
                    .Select(c => (c, ListingSearch.Score(c.Title, g)))
                    .Where(x => x.Item2 >= MatchThreshold)
                    .OrderByDescending(x => x.Item2).Take(4).ToList();
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
            }
        }

        var searchNote = Listings.SearchNote + (target is not null ? $" on {target.Host}." : ".");
        if (found.Count == 0 && job.Kind == "listing-web")
        {
            var web = await SearchWebAsync(g, target, rejected, token, ct);
            if (web.Stop) return;
            note = web.Note ?? note;
            found = web.Found;
            searchNote = Listings.SearchNote + " the web.";
        }

        if (found.Count > 0)
        {
            await OfferCandidatesAsync(g, found.Select(f => f.Candidate).Take(Listings.MaxCandidateImages).ToList(), searchNote, target, token, ct);
            return;
        }
        Ask(g, note);
    }

    // Reads the listing and stores its photos. False when nothing usable came back.
    private async Task<bool> ApplyListingAsync(Garment g, ListingSource source, IReadOnlyCollection<Evidence> evidence, CancellationToken ct)
    {
        var info = source.PageUrl is null ? null : await listings.FetchAsync(source.PageUrl, ct);
        // A page with only a title (a shop's error page, a sign-in wall) isn't the listing. Its title mustn't rename the garment.
        if (!Listings.IsUsable(info)) info = null;
        var urls = new List<string>();
        if (source.ImageUrl is not null) urls.Add(source.ImageUrl);
        // The page's main photos are one colorway of many. The garment's color, an order line or its name says which is theirs.
        var colorway = info?.VariantFor(Listings.ColorHints(g, evidence));
        // A page of several colorways where none is known to be theirs: its photos may be another color.
        var unsure = info is { HasColorways: true } && colorway is null;
        if (info is not null) urls.AddRange(colorway is null ? info.Images : info.ImagesFor(colorway.Color));
        urls = ListingParser.DistinctImages(urls).Take(Listings.MaxImages).ToList();

        var existing = await db.Media.Where(m => m.GarmentId == g.Id && m.Kind == "listing").ToListAsync(ct);
        // The picked search result already brought its picture along. When it's one of the listing's photos it becomes one, with no second download.
        var picked = source.From?.AssetId is { } pickedId ? await db.Media.FirstOrDefaultAsync(m => m.Id == pickedId && m.GarmentId == g.Id && m.Kind == "candidate", ct) : null;
        if (picked is not null && picked.SourceUrl is not null && urls.Contains(picked.SourceUrl) && existing.All(m => m.SourceUrl != picked.SourceUrl && m.Sha256 != picked.Sha256))
        {
            picked.Kind = "listing";
            existing.Add(picked);
            picked = null;
        }
        var hashes = existing.Select(m => m.Sha256).OfType<string>().ToHashSet();
        Guid? first = null;
        var storageFull = false;
        foreach (var url in urls)
        {
            if (existing.FirstOrDefault(m => m.SourceUrl == url) is { } kept)
            {
                first ??= kept.Id;
                continue;
            }
            if (await listings.DownloadImageAsync(url, info?.ArchiveTimestamp, MaxListingImageBytes, ct) is not { } download) continue;
            var sha = Convert.ToHexString(SHA256.HashData(download.Bytes));
            if (!hashes.Add(sha))
            {
                first ??= existing.FirstOrDefault(m => m.Sha256 == sha)?.Id;
                continue;
            }
            Photo image;
            try { image = Imaging.Load(download.Bytes); }
            catch (UnsupportedPhotoException) { continue; }
            using (image)
            {
                if (await StorePhotoAsync(g.OwnerId, g.Id, "listing", download.Bytes, image, download.Type, sha, url, ct) is not { } asset)
                {
                    storageFull = true;
                    break;
                }
                existing.Add(asset);
                first ??= asset.Id;
            }
        }
        if (first is null && picked is not null)
        {
            // The listing's own photos didn't come through, so the result's picture stands in.
            picked.Kind = "listing";
            existing.Add(picked);
            first = picked.Id;
            picked = null;
        }
        if (info is null && first is null) return false;
        // Several of the person's links are still open, so the order's photo doesn't settle which listing it is.
        var choosing = source.AwaitingChoice;
        // A picked picture that didn't become a listing photo has done its job.
        if (picked is not null && source.From is { } pickedFrom) pickedFrom.AssetId = null;

        // Shop photos win over the person's own unless they've already picked which to show, or they may be another color.
        if (first is { } chosen && (g.ListingAssetId is null || existing.All(m => m.Id != g.ListingAssetId))
            && !(unsure && g.OriginalAssetId is not null && source.ImageUrl is null))
        {
            g.ListingAssetId = chosen;
            g.ImageSource = "listing";
        }
        if (info is not null)
        {
            Listings.ApplyLabels(g, info, colorway);
            await FillMeasurementsAsync(g, info.SizeChart, ct);
        }
        await GarmentDisplay.ApplyAsync(db, g, ct);
        if (await ShopCutout.QueueAsync(db, g, ct) is { } cutout) _followUps.Add(cutout);

        if (source.From is { } from)
        {
            // A link the person gave is their own pick, so it becomes the confirmed match.
            from.Status = "confirmed";
            from.Title ??= Listings.Clip(info?.Name, 300);
            from.ImageUrl ??= Listings.Clip(urls.FirstOrDefault(), 1000);
            from.Price ??= info?.PriceText;
            from.Sku ??= Listings.Clip(info?.Sku, 100);
        }
        if (source.PageUrl is not null && g.MatchStatus != "confirmed")
        {
            g.MatchStatus = "confirmed";
            g.RetailerUrl = source.PageUrl;
            g.MatchReason = "From your link.";
        }
        g.RetailerTitle ??= Listings.Clip(info?.Name, 300);
        if (choosing)
        {
            g.ListingStatus = "question";
            g.ListingNote = null;
            g.UpdatedAt = DateTimeOffset.UtcNow;
            return true;
        }
        if (Listings.IsListingQuestion(g.PendingQuestion)) { g.PendingQuestion = null; g.PendingOptions = []; }

        g.ListingStatus = "found";
        var host = Listings.HostOf(source.PageUrl ?? source.ImageUrl);
        g.ListingNote = first is null
            ? storageFull ? StorageLimit.ListingPhotosSkipped : "Found the listing, but it had no usable photos."
            : info?.Archived == true ? "From the web archive" : host is null ? "From the shop" : $"From {host}";
        g.UpdatedAt = DateTimeOffset.UtcNow;
        return true;
    }

    // Listings read before colorways were tracked can hold only another color's photos. A catalog redo reads the page again
    // and stores this color's photos when they're missing. Returns the stored photos of this color, or null when there's nothing to prefer.
    private async Task<HashSet<Guid>?> RefreshColorwayImagesAsync(Garment g, CancellationToken ct)
    {
        if (g.MatchStatus != "confirmed" || g.RetailerUrl is not { } pageUrl || !SafeFetch.IsWebUrl(pageUrl, out _)) return null;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var info = await listings.FetchAsync(pageUrl, timeout.Token);
            var evidence = await db.Evidence.Where(e => e.GarmentId == g.Id && e.Status == "confirmed").ToListAsync(ct);
            if (!Listings.IsUsable(info) || info!.VariantFor(Listings.ColorHints(g, evidence)) is not { } variant
                || info.ColorwayImages(variant.Color) is not { Count: > 0 } colorway)
            {
                logger.LogInformation("Listing for garment {GarmentId} had no photos of its colorway to refresh", g.Id);
                return null;
            }
            var wanted = colorway.Take(Listings.MaxImages).ToList();
            var existing = await db.Media.Where(m => m.GarmentId == g.Id && m.Kind == "listing").ToListAsync(ct);
            var ids = new HashSet<Guid>();
            foreach (var url in wanted)
            {
                if (existing.FirstOrDefault(m => m.SourceUrl == url) is { } kept) { ids.Add(kept.Id); continue; }
                if (await listings.DownloadImageAsync(url, info.ArchiveTimestamp, MaxListingImageBytes, timeout.Token) is not { } download) continue;
                var sha = Convert.ToHexString(SHA256.HashData(download.Bytes));
                if (existing.FirstOrDefault(m => m.Sha256 == sha) is { } same) { ids.Add(same.Id); continue; }
                Photo image;
                try { image = Imaging.Load(download.Bytes); }
                catch (UnsupportedPhotoException) { continue; }
                using (image)
                {
                    if (await StorePhotoAsync(g.OwnerId, g.Id, "listing", download.Bytes, image, download.Type, sha, url, ct) is not { } asset) break;
                    existing.Add(asset);
                    ids.Add(asset.Id);
                }
            }
            return ids;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not DbUpdateException)
        {
            // Best effort: the redo goes ahead with the photos already stored.
            logger.LogWarning(ex, "Couldn't refresh listing photos for garment {GarmentId}", g.Id);
            return null;
        }
    }

    private sealed record WebOutcome(bool Stop, string? Note, List<(ListingCandidate Candidate, double Score)> Found);

    // One paid call at most, only for a known brand, inside the monthly allowance, and never twice for the same details.
    private async Task<WebOutcome> SearchWebAsync(Garment g, SearchTarget? target, HashSet<string> rejected, CancellationToken token, CancellationToken ct)
    {
        var options = webIq.Value;
        if (!options.Enabled) return new WebOutcome(false, WebUnavailableNote, []);
        if (string.IsNullOrWhiteSpace(g.Brand))
        {
            g.PendingQuestion = Listings.BrandQuestion;
            g.PendingOptions = [Listings.LinkOption, Listings.SkipOption];
            g.ListingStatus = "question";
            g.ListingNote = null;
            return new WebOutcome(true, null, []);
        }
        var fingerprint = Listings.Fingerprint(g);
        if (g.WebSearchKey == fingerprint) return new WebOutcome(false, AlreadySearchedNote, []);
        if (!await WebIq.TryReserveAsync(db, options.MonthlyLimit, DateTimeOffset.UtcNow, ct)) return new WebOutcome(false, AllowanceUsedNote, []);

        // Saved straight away, so a crash after the call can't lead to paying for the same search again.
        g.WebSearchKey = fingerprint;
        await db.SaveChangesAsync(ct);

        List<ListingCandidate>? results;
        try
        {
            results = await listings.SearchWebAsync(options.Key!, ListingSearch.WebQuery(g), target?.KnownHost == true ? target.Host : null, token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            results = null;
        }
        if (results is null) return new WebOutcome(false, WebUnavailableNote, []);

        var found = new List<(ListingCandidate, double)>();
        foreach (var result in results.Where(r => Listings.NormalizeUrl(r.Url) is { } u && !rejected.Contains(u)).Take(4))
        {
            // The search only gives a title and a link. The page itself has the photo and the real product name.
            ListingInfo? info = null;
            try { info = await listings.FetchLiveAsync(result.Url, token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
            var title = Listings.Clip(info?.Name ?? result.Title, 300)!;
            found.Add((new ListingCandidate(result.Url, title, info?.Images.FirstOrDefault(), info?.PriceText), ListingSearch.Score(title, g)));
        }
        return new WebOutcome(false, found.Count == 0 ? "The web search didn't find it." : null, found.OrderByDescending(f => f.Item2).ToList());
    }

    private async Task OfferCandidatesAsync(Garment g, List<ListingCandidate> candidates, string note, SearchTarget? target, CancellationToken token, CancellationToken ct)
    {
        // Results from an earlier search make way for these. The person's own links and choices stay.
        var old = await db.Evidence.Where(e => e.GarmentId == g.Id && e.Status == "candidate" && e.Notes != null && e.Notes.StartsWith(Listings.SearchNote)).ToListAsync(ct);
        foreach (var e in old) e.Status = "expired";

        var added = new List<Evidence>();
        foreach (var c in candidates)
        {
            var e = new Evidence
            {
                OwnerId = g.OwnerId, GarmentId = g.Id, Kind = "url", Url = Listings.Clip(c.Url, 1000), Title = Listings.Clip(c.Title, 300),
                Retailer = Listings.Clip(Listings.HostOf(c.Url) ?? target?.Host, 100), ImageUrl = Listings.Clip(c.ImageUrl, 1000),
                Price = Listings.Clip(PriceFrom(c.Price), 40), Notes = note, Status = "candidate",
            };
            db.Evidence.Add(e);
            added.Add(e);
        }
        // The page only allows Cloakroom's own images, so each result's picture is kept privately for the cards.
        foreach (var e in added.Where(e => e.ImageUrl is not null))
        {
            try { e.AssetId = await StoreCandidateImageAsync(g, e.ImageUrl!, token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { break; }
        }
        // Only ask when nothing else is waiting on the person. Their own question always comes first.
        if (Listings.IsListingQuestion(g.PendingQuestion))
        {
            var (question, options) = Listings.CandidateQuestion(added);
            g.PendingQuestion = question;
            g.PendingOptions = options;
        }
        g.ListingStatus = "question";
        g.ListingNote = null;
        g.UpdatedAt = DateTimeOffset.UtcNow;
    }

    private async Task<Guid?> StoreCandidateImageAsync(Garment g, string url, CancellationToken ct)
    {
        if (await listings.DownloadImageAsync(url, null, Listings.MaxCandidateImageBytes, ct) is not { } download) return null;
        if (!Listings.CandidateImageTypes.Contains(download.Type)) return null;
        Photo image;
        try { image = Imaging.Load(download.Bytes); }
        catch (UnsupportedPhotoException) { return null; }
        using (image)
        {
            var sha = Convert.ToHexString(SHA256.HashData(download.Bytes));
            return (await StorePhotoAsync(g.OwnerId, g.Id, "candidate", download.Bytes, image, download.Type, sha, url, ct))?.Id;
        }
    }

    // Shopify's suggest gives "128.00"; web results come back already formatted.
    private static string? PriceFrom(string? price) =>
        decimal.TryParse(price, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var p)
            ? Listings.FormatPrice(p, null) : price;

    private void Ask(Garment g, string? note)
    {
        var options = webIq.Value;
        if (Listings.IsListingQuestion(g.PendingQuestion))
        {
            g.PendingQuestion = Listings.AskQuestion;
            g.PendingOptions = Listings.AskOptions(options.Enabled && !string.IsNullOrWhiteSpace(g.Brand) && note is not (AlreadySearchedNote or AllowanceUsedNote));
            g.ListingStatus = "question";
        }
        else
        {
            // Another question is open. Asking for a link can wait, so the lookup just ends here.
            g.ListingStatus = "not-found";
        }
        g.ListingNote = note ?? (string.IsNullOrWhiteSpace(g.Brand) ? "I need the brand or a product link to find the shop's photos." : "The shop's own search didn't find it.");
        g.UpdatedAt = DateTimeOffset.UtcNow;
    }
}
