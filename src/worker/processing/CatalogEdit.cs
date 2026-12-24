using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

// Makes a catalog photo for one revision: picks the best references, then uses the shop's own clean product photo,
// or has the image model redraw the item and checks the result, retrying with the reasons. Without an image model the
// person's photo only gets its background replaced, and that's labeled as cleanup, never as a catalog photo.
public sealed partial class JobProcessor
{
    // New attempts stop after this, so the job finishes well inside the queue's five-minute claim.
    private static readonly TimeSpan CatalogTime = TimeSpan.FromSeconds(120);
    private const int MaxCandidates = 6;
    // Shop photos at least this sharp can stand in when every AI attempt failed.
    private const int MinFallbackShopSide = 600;

    private sealed record CatalogSource(CatalogCandidate Candidate, MediaAsset Asset, byte[] Bytes);
    private sealed record CatalogResult(Photo Image, string Notes, string Method);

    private async Task<CatalogResult> MakeCatalogPhotoAsync(PhotoRevision revision, Garment garment, EditOptions options, HashSet<Guid>? colorway, CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        var sources = await CatalogSourcesAsync(garment, colorway, ct);
        if (sources.Count == 0) throw new UnsupportedPhotoException("Couldn't make a catalog photo: there's no photo of this piece yet. Add one first.");
        var hasOwnPhoto = sources.Any(s => !s.Candidate.Shop);

        var aiAllowed = !await db.StyleProfiles.AsNoTracking().Where(p => p.OwnerId == garment.OwnerId).Select(p => p.AiOptOut).FirstOrDefaultAsync(ct);
        var imageReady = !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageEndpoint"]) && !string.IsNullOrWhiteSpace(config["Cloakroom:Ai:ImageKey"]);
        var paused = imageReady && aiAllowed && await budget.IsPausedAsync(AiKind.Image, ct);
        var canGenerate = imageReady && aiAllowed && !paused;
        var why = !imageReady ? "AI photo editing isn't set up" : !aiAllowed ? "AI is turned off in Settings" : "AI is paused until next month";

        var candidates = sources.Count > 1 && aiAllowed ? await ClassifyAsync(sources, ct) : sources.Select(s => s.Candidate).ToList();
        var ranked = CatalogReferences.Rank(candidates);
        var byId = sources.ToDictionary(s => s.Candidate.AssetId);
        var primary = ranked.FirstOrDefault();
        var route = !options.ReplaceBackground && hasOwnPhoto ? CatalogRoute.Cleanup : CatalogPlan.Choose(primary, hasOwnPhoto, canGenerate, revision.Instruction);
        logger.LogInformation("Catalog photo for garment {GarmentId}: {Route} from {References} references", garment.Id, route, ranked.Count);

        if (route == CatalogRoute.Shop && TryShopPhoto(byId[primary!.AssetId], options, "The shop's product photo on the catalog background.") is { } shop)
            return shop;
        if (route == CatalogRoute.Shop && canGenerate) route = CatalogRoute.Generate;

        if (route == CatalogRoute.Generate)
        {
            // With the classifier's verdicts, so official photos are known as such.
            var references = ranked.Select(c => byId[c.AssetId] with { Candidate = c }).ToList();
            var style = CatalogStyles.For(garment.Category, garment.Name);
            var item = new CatalogItem(garment.Category, garment.Name, garment.Color, garment.Pattern, garment.Brand, revision.Presentation);
            var studio = new HttpCatalogStudio(this, config, budget, http, logger, references, item, style);
            var outcome = await CatalogRun.RunAsync(studio,
                feedback => CatalogPrompt.Build(item, style, references[0].Candidate.Shop, references.Count, revision.Instruction, feedback),
                () => clock.Elapsed < CatalogTime, ct);
            logger.LogInformation("Catalog photo for garment {GarmentId}: {Result} after {Attempts} attempts", garment.Id, outcome.Passed ? "passed" : "failed", outcome.Attempts);
            if (outcome.Image is { } generated)
            {
                using var image = Imaging.Load(generated);
                var (staged, layout) = Imaging.Stage(image, options, style.Accessory);
                var official = references.Any(r => CatalogReferences.IsOfficial(r.Candidate));
                var from = references.Count == 1 ? (references[0].Candidate.Shop ? (official ? "the official product photo" : "the shop's photo") : "your photo")
                    : references.All(r => r.Candidate.Shop) ? $"{references.Count} shop photos"
                    : references.Any(r => r.Candidate.Shop) ? (official ? "your photos and the official product photos" : "your photos and the shop's") : $"{references.Count} of your photos";
                var check = outcome.Reviewed ? "Checked against the originals." : "The visual check was skipped, so compare it with the original.";
                return new CatalogResult(staged, $"AI catalog photo made from {from}. {check} {studio.ColorNote} {layout}".Replace("  ", " "), CatalogMethod.Generated);
            }

            var reasons = outcome.OutOfBudget && outcome.Attempts == 0 ? AiBudget.PausedMessage : CatalogRun.Describe(outcome.Problems);
            // The shop's own photo is still a true picture of the item, when it's sharp enough to show.
            var fallback = ranked.Where(c => CatalogPlan.IsUsableShopPhoto(c, hasOwnPhoto) && c.LongSide >= MinFallbackShopSide).Select(c => byId[c.AssetId]).FirstOrDefault();
            if (fallback is not null && TryShopPhoto(fallback, options, $"The AI version didn't pass the checks ({reasons}), so this is the shop's product photo.") is { } shopFallback)
                return shopFallback;
            throw new UnsupportedPhotoException(Clip($"Couldn't make a catalog photo: {reasons}. Keep the original or ask for another version."));
        }

        if (route == CatalogRoute.Cleanup)
        {
            var own = sources.First(s => !s.Candidate.Shop);
            using var photo = Imaging.Load(own.Bytes);
            // A background that wasn't removed isn't a catalog edit, so nothing is offered in that case.
            if (options.ReplaceBackground && !Imaging.Separates(photo))
                throw new UnsupportedPhotoException(Clip($"Couldn't make a catalog photo: {why}, and the piece doesn't stand out from its background. Keep the original, or retake it on a plain surface."));
            var (edited, notes) = Imaging.Catalog(photo, options);
            var label = options.ReplaceBackground ? $"Background cleanup only, not an AI catalog photo: {why}." : "Your photo with its background kept.";
            return new CatalogResult(edited, $"{label} {notes}", CatalogMethod.Cleanup);
        }

        if (ranked.Count == 0)
            throw new UnsupportedPhotoException("Couldn't make a catalog photo: none of the photos clearly shows this piece, and shop photos of another color don't count. Add a photo of it, or a product link for the same color.");
        throw new UnsupportedPhotoException(Clip($"Couldn't make a catalog photo: {why}, and there's no clean shop photo to use."));
    }

    private static string Clip(string s) => s.Length <= 500 ? s : s[..497] + "...";

    private static CatalogResult? TryShopPhoto(CatalogSource source, EditOptions options, string label)
    {
        var photo = Imaging.Load(source.Bytes);
        using (photo)
        {
            if (!Imaging.Separates(photo)) return null;
            var (edited, notes) = Imaging.Catalog(photo, options with { Rotate = 0 });
            return new CatalogResult(edited, $"{label} {notes}", CatalogMethod.Shop);
        }
    }

    // The person's photos first, then the confirmed listing's, chosen shop photo first. Shop photos of an unconfirmed match never count.
    // Photos of the garment's own colorway, when known, come before the shop's other photos.
    private async Task<List<CatalogSource>> CatalogSourcesAsync(Garment garment, HashSet<Guid>? colorway, CancellationToken ct)
    {
        var media = await db.Media.AsNoTracking()
            .Where(m => m.GarmentId == garment.Id && (m.Kind == "original" || m.Kind == "view" || m.Kind == "listing"))
            .ToListAsync(ct);
        // Shop photos the redo just stored aren't saved until the job finishes.
        media = media.Concat(db.ChangeTracker.Entries<MediaAsset>()
                .Where(e => e.State == EntityState.Added && e.Entity.GarmentId == garment.Id && e.Entity.Kind == "listing").Select(e => e.Entity))
            .OrderBy(m => m.CreatedAt).ToList();
        var ordered = media.Where(m => m.Id == garment.OriginalAssetId)
            .Concat(media.Where(m => m.Kind == "view" && m.View is not ("label" or "tag")).Take(2))
            .Concat(garment.MatchStatus == "confirmed"
                ? media.Where(m => m.Kind == "listing").OrderByDescending(m => colorway?.Contains(m.Id) == true)
                    .ThenByDescending(m => m.Id == garment.ListingAssetId).Take(3)
                : [])
            .Take(MaxCandidates).ToList();

        var sources = new List<CatalogSource>();
        foreach (var asset in ordered)
        {
            byte[] bytes;
            try { bytes = await ReadAsync(asset.BlobName, ct); }
            catch (Azure.RequestFailedException ex) when (ex.Status == 404) { continue; }
            try
            {
                using var photo = Imaging.Load(bytes);
                var shop = asset.Kind == "listing";
                var plain = shop && Imaging.Inspect(photo).BorderSpread < 12;
                sources.Add(new CatalogSource(new CatalogCandidate(asset.Id, shop, photo.Width, photo.Height, asset.Id == garment.OriginalAssetId, PlainBorder: plain), asset, bytes));
            }
            catch (UnsupportedPhotoException) { }
        }
        return sources;
    }

    // One cheap vision call that says which photos show the product alone and whether the shop's match the person's colorway.
    // Without it the heuristics in CatalogReferences decide.
    private async Task<List<CatalogCandidate>> ClassifyAsync(List<CatalogSource> sources, CancellationToken ct)
    {
        var plain = sources.Select(s => s.Candidate).ToList();
        var (endpoint, key, model) = (config["Cloakroom:Ai:Endpoint"], config["Cloakroom:Ai:Key"], config["Cloakroom:Ai:Model"]);
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model)) return plain;
        if (!await budget.TryUseAsync(AiKind.Text, ct)) return plain;
        var content = new List<object>();
        foreach (var (source, index) in sources.Select((s, i) => (s, i)))
        {
            content.Add(new { type = "text", text = $"Image {index + 1}: {(source.Candidate.Shop ? "from the shop" : "the owner's photo")}" });
            content.Add(DataUrl(source.Bytes, 512));
        }
        var answer = await ChatAsync(endpoint!, key!, model!, CatalogReferences.ClassifyPrompt, content, ct);
        return answer is null ? plain : CatalogReferences.Apply(plain, answer);
    }

    private static object DataUrl(byte[] bytes, int size)
    {
        using var image = Imaging.Load(bytes);
        using var small = image.ResizeToFit(size, size);
        return new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(small.Encode(PhotoFormat.Jpeg, 85)) } };
    }

    // A JSON answer from the text model, or null when it couldn't be reached.
    private async Task<string?> ChatAsync(string endpoint, string key, string model, string system, List<object> content, CancellationToken ct)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/chat/completions");
            request.Headers.Authorization = new("Bearer", key);
            request.Content = JsonContent.Create(new
            {
                model,
                response_format = new { type = "json_object" },
                messages = new object[] { new { role = "system", content = system }, new { role = "user", content } },
            });
            using var response = await http.CreateClient("images").SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Catalog check model returned {Status}", (int)response.StatusCode);
                return null;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            return doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString();
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Catalog check model unavailable: {Message}", ex.Message);
            return null;
        }
    }

    private sealed class HttpCatalogStudio(JobProcessor owner, IConfiguration config, AiBudget budget, IHttpClientFactory http, ILogger logger,
        List<CatalogSource> references, CatalogItem item, CatalogStyle style) : ICatalogStudio
    {
        private const int BusyRetries = 2;
        // The image deployment's rate limit is low, so jobs running side by side take turns instead of tripping it.
        private static readonly SemaphoreSlim ImageGate = new(1, 1);
        private readonly List<byte[]> _pngs = references.Select(r => Imaging.ToPng(r.Bytes)).ToList();
        private readonly (GarmentColor? Color, double Lightness, string Source) _target = ColorTarget(references, item);

        public string ColorNote => _target.Color is null ? "" : $"Color matched to {_target.Source}.";

        // The garment color the result is held to. A packshot's exposure is trustworthy, a phone photo's isn't, so brightness follows it less.
        private static (GarmentColor?, double, string) ColorTarget(List<CatalogSource> references, CatalogItem item)
        {
            if (CatalogReferences.ColorTarget(references.Select(r => r.Candidate).ToList()) is not { } pick) return (null, 0, "");
            var source = references.First(r => r.Candidate.AssetId == pick.AssetId);
            using var photo = Imaging.Load(source.Bytes);
            var clean = Imaging.Inspect(photo).BorderSpread < 20;
            var color = ColorFidelity.Measure(photo, clean, whiteBalance: !pick.Shop);
            var official = CatalogReferences.IsOfficial(pick);
            var label = official ? "the official product photo" : pick.Shop ? "the shop's photo" : "your photo, white-balanced";
            // A gray or black piece still looking tinted after white balance means the room's light was too strong to take out
            // (lamps on a light gray reads as beige). Its label says it has no hue, so only its brightness is taken from the photo.
            if (!official && color is not null && CatalogReferences.IsNeutralColor(item.Color) && Math.Sqrt(color.A * color.A + color.B * color.B) > 8)
            {
                color = color with { A = 0, B = 0, Others = null };
                label = $"your photo's brightness, kept {item.Color} as labeled";
            }
            return (color, pick.Shop || clean ? 1.0 : 0.5, label);
        }

        public async Task<byte[]?> GenerateAsync(string prompt, CancellationToken ct)
        {
            if (!await budget.TryUseAsync(AiKind.Image, ct)) return null;
            for (var attempt = 0; ; attempt++)
            {
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(config["Cloakroom:Ai:ImageModel"] ?? "gpt-image-1"), "model");
                form.Add(new StringContent(prompt), "prompt");
                form.Add(new StringContent(style.Size), "size");
                form.Add(new StringContent("medium"), "quality");
                for (var i = 0; i < _pngs.Count; i++)
                {
                    var part = new ByteArrayContent(_pngs[i]);
                    part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                    form.Add(part, "image[]", $"reference{i + 1}.png");
                }
                using var request = new HttpRequestMessage(HttpMethod.Post, config["Cloakroom:Ai:ImageEndpoint"]!.TrimEnd('/') + "/images/edits") { Content = form };
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", config["Cloakroom:Ai:ImageKey"]);
                await ImageGate.WaitAsync(ct);
                HttpResponseMessage response;
                try { response = await http.CreateClient("images").SendAsync(request, ct); }
                finally { ImageGate.Release(); }
                using var _ = response;
                if (response.IsSuccessStatusCode)
                {
                    using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                    var b64 = doc.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString();
                    if (string.IsNullOrEmpty(b64)) throw new UnsupportedPhotoException("Couldn't make a catalog photo: the image service sent back nothing. Try again later.");
                    var bytes = Convert.FromBase64String(b64);
                    if (_target.Color is not { } target) return bytes;
                    using var photo = Imaging.Load(bytes);
                    if (ColorFidelity.Match(photo, target, _target.Lightness) is not { } change) return bytes;
                    logger.LogInformation("Catalog photo color matched to {Source} ({Balance}, {Confident}): ΔE {Before:0.0} to {After:0.0}",
                        _target.Source, target.Balance, change.Confident ? "confident" : "gentle", change.Before, change.After);
                    return photo.Encode(PhotoFormat.Png);
                }
                var status = (int)response.StatusCode;
                logger.LogWarning("Catalog image request failed with {Status}", status);
                // Busy or briefly down: wait as asked, a couple of times, within the same allowance. After that the job retries later.
                if (response.StatusCode == HttpStatusCode.TooManyRequests || status >= 500)
                {
                    if (attempt >= BusyRetries) throw new HttpRequestException($"The image service is busy ({status}).");
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(10);
                    await Task.Delay(wait > TimeSpan.FromSeconds(20) ? TimeSpan.FromSeconds(20) : wait < TimeSpan.Zero ? TimeSpan.Zero : wait, ct);
                    continue;
                }
                // A refusal (for example the provider's safety filter) won't change on retry.
                throw new UnsupportedPhotoException("Couldn't make a catalog photo: the image service turned this photo down. Keep the original or try another photo.");
            }
        }

        public CatalogMetrics Inspect(byte[] image)
        {
            using var photo = Imaging.Load(image);
            var m = Imaging.Inspect(photo);
            // Only a clear reference color is held against the result; an unclear one was corrected gently and isn't judged.
            var delta = _target.Color is { } target ? ColorFidelity.Difference(photo, target, _target.Lightness) : null;
            return new CatalogMetrics(m.PlateDistance, m.BorderSpread, m.Coverage, m.Found, m.TouchesEdge, delta);
        }

        public async Task<CatalogVerdict?> ReviewAsync(byte[] image, CancellationToken ct)
        {
            var (endpoint, key, model) = (config["Cloakroom:Ai:Endpoint"], config["Cloakroom:Ai:Key"], config["Cloakroom:Ai:Model"]);
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model)) return null;
            if (!await budget.TryUseAsync(AiKind.Text, ct)) return null;
            var content = new List<object> { new { type = "text", text = CatalogReview.UserText(item) } };
            foreach (var (reference, index) in references.Select((r, i) => (r, i)))
            {
                var kind = CatalogReferences.IsOfficial(reference.Candidate) ? " (official product photo, same colorway)" : reference.Candidate.Shop ? " (shop photo)" : "";
                content.Add(new { type = "text", text = $"Reference {index + 1}{kind}:" });
                content.Add(DataUrl(reference.Bytes, 768));
            }
            content.Add(new { type = "text", text = "Candidate catalog photo:" });
            content.Add(DataUrl(image, 1024));
            var answer = await owner.ChatAsync(endpoint!, key!, model!, CatalogReview.SystemPrompt, content, ct);
            return answer is null ? null : CatalogReview.Parse(answer);
        }
    }
}
