using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

// Makes a catalog photo for one revision: picks the best references, then uses the shop's own clean product photo cut
// out, or has the image model redraw the item and checks the result, retrying with the reasons. Every catalog photo has a
// transparent background. Without an image model, a redo the person asked for only cuts their photo out, and that's
// labeled as cleanup, never as a catalog photo; a new piece just keeps its original photo until one can be made.
public sealed partial class JobProcessor
{
    // New attempts stop after this, so the job finishes well inside the queue's five-minute claim.
    private static readonly TimeSpan CatalogTime = TimeSpan.FromSeconds(120);
    // A failed redo gets one more round with a matching piece as a guide, while this much time is left of the claim.
    private static readonly TimeSpan RetryTime = TimeSpan.FromSeconds(200);
    // Shop photos at least this sharp can stand in when every AI attempt failed.
    private const int MinFallbackShopSide = 600;

    private sealed record CatalogSource(CatalogCandidate Candidate, MediaAsset Asset, byte[] Bytes);
    private sealed record CatalogResult(Photo Image, string Notes, string Method);

    // Plate color siblings are shown on, so the model sees their shape rather than a checkerboard or black.
    private static readonly Rgba Plate = new(0xF5, 0xF3, 0xEF);

    // intake: the first photo of a new piece. It never gets a cleanup: without the AI it keeps its original photo.
    private async Task<CatalogResult> MakeCatalogPhotoAsync(PhotoRevision revision, Garment garment, EditOptions options, HashSet<Guid>? colorway,
        CancellationToken ct, Guid? jobId = null, bool intake = false)
    {
        var clock = Stopwatch.StartNew();
        if (!options.ReplaceBackground)
            throw new UnsupportedPhotoException("A catalog photo never keeps the original background. Choose Use original to show your photo as it is.");
        await ReportAsync(jobId, "Finding references", 5, ct);
        if (CatalogSubmission.Is(revision.Instruction) && revision.SourceAssetId is { } handedIn)
            return await SubmittedAsync(revision, garment, options, handedIn, ct, jobId);
        if (revision.SourceAssetId is { } shopAsset) return await ShopCutoutAsync(garment, shopAsset, options, ct);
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
        var route = CatalogPlan.Choose(primary, hasOwnPhoto, canGenerate, revision.Instruction);
        logger.LogInformation("Catalog photo for garment {GarmentId}: {Route} from {References} references", garment.Id, route, ranked.Count);
        if (intake && route == CatalogRoute.Cleanup) throw new CatalogDeferredException(why);

        if (route == CatalogRoute.Shop && TryShopPhoto(byId[primary!.AssetId], options, "The shop's product photo, cut out.") is { } shop)
            return shop;
        if (route == CatalogRoute.Shop && canGenerate) route = CatalogRoute.Generate;

        if (route == CatalogRoute.Generate)
        {
            // With the classifier's verdicts, so official photos are known as such.
            var references = ranked.Select(c => byId[c.AssetId] with { Candidate = c }).ToList();
            var style = CatalogStyles.For(garment.Category, garment.Name);
            var item = new CatalogItem(garment.Category, garment.Name, garment.Color, garment.Pattern, garment.Brand, revision.Presentation);
            await ReportAsync(jobId, "Finding references", 12, ct);
            var sibling = await SiblingAsync(garment, ct);
            var studio = new HttpCatalogStudio(this, config, budget, http, logger, references, item, style, sibling?.Bytes);
            Task Progress(CatalogStep step) => ReportAsync(jobId, step.Stage, step.Percent, ct);
            string Prompt(IReadOnlyList<CatalogProblem>? feedback) =>
                CatalogPrompt.Build(item, style, references[0].Candidate.Shop, studio.ImageCount, revision.Instruction, feedback, studio.HasSibling);
            var outcome = await CatalogRun.RunAsync(studio, Prompt, () => clock.Elapsed < CatalogTime, ct, progress: Progress);
            // One more round when every attempt failed, guided by a matching piece that came out well, before giving up.
            if (!outcome.Passed && !outcome.OutOfBudget && sibling is not null && clock.Elapsed < RetryTime)
            {
                logger.LogInformation("Catalog photo for garment {GarmentId}: retrying with sibling {Sibling}", garment.Id, sibling.GarmentId);
                await ReportAsync(jobId, "Retrying with a matching piece as a guide", 80, ct);
                var first = outcome;
                outcome = await CatalogRun.RunAsync(studio, feedback => Prompt(feedback ?? first.Problems), () => clock.Elapsed < RetryTime, ct, maxAttempts: 2);
                outcome = outcome with { Attempts = first.Attempts + outcome.Attempts, Problems = outcome.Passed ? outcome.Problems : first.Problems.Concat(outcome.Problems).ToList() };
            }
            logger.LogInformation("Catalog photo for garment {GarmentId}: {Result} after {Attempts} attempts", garment.Id,
                !outcome.Passed ? "failed" : outcome.Problems.Count > 0 ? "accepted with minor differences" : "passed", outcome.Attempts);
            if (outcome.Image is { } generated)
            {
                await ReportAsync(jobId, "Fixing color", 90, ct);
                using var image = Imaging.Load(generated);
                var (staged, layout) = Imaging.Stage(image, options, style.Accessory);
                var official = references.Any(r => CatalogReferences.IsOfficial(r.Candidate));
                var from = references.Count == 1 ? (references[0].Candidate.Shop ? (official ? "the official product photo" : "the shop's photo") : "your photo")
                    : references.All(r => r.Candidate.Shop) ? $"{references.Count} shop photos"
                    : references.Any(r => r.Candidate.Shop) ? (official ? "your photos and the official product photos" : "your photos and the shop's") : $"{references.Count} of your photos";
                if (studio.HasSibling) from += $", shaped like your {sibling!.Color ?? "other"} one";
                var check = !outcome.Reviewed ? "The visual check was skipped, so compare it with the original."
                    : outcome.Problems.Count > 0 ? $"Checked against the originals; small differences left: {CatalogRun.Describe(outcome.Problems).ToLowerInvariant()}."
                    : "Checked against the originals.";
                return new CatalogResult(staged, $"AI catalog photo made from {from}. {check} {studio.ColorNote} {studio.TextureNote} {layout}".Replace("  ", " ").Replace("  ", " "), CatalogMethod.Generated);
            }

            if (intake && outcome.OutOfBudget && outcome.Attempts == 0) throw new CatalogDeferredException("AI is paused until next month");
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
            if (!Imaging.Separates(photo))
                throw new UnsupportedPhotoException(Clip($"Couldn't make a catalog photo: {why}, and the piece doesn't stand out from its background. Keep the original, or retake it on a plain surface."));
            var (edited, notes) = Imaging.Catalog(photo, options);
            return new CatalogResult(edited, $"Background cleanup only, not an AI catalog photo: {why}. {notes}", CatalogMethod.Cleanup);
        }

        if (ranked.Count == 0)
            throw new UnsupportedPhotoException("Couldn't make a catalog photo: none of the photos clearly shows this piece, and shop photos of another color don't count. Add a photo of it, or a product link for the same color.");
        throw new UnsupportedPhotoException(Clip($"Couldn't make a catalog photo: {why}, and there's no clean shop photo to use."));
    }

    // A catalog photo ChatGPT drew with its own image tool. It gets the same cutout, color and texture fixes and the same
    // checks as an attempt made here, in one round: applied when it passes, turned down with the reasons when it doesn't.
    private async Task<CatalogResult> SubmittedAsync(PhotoRevision revision, Garment garment, EditOptions options, Guid assetId, CancellationToken ct, Guid? jobId)
    {
        var asset = await db.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == assetId && m.GarmentId == garment.Id && m.Kind == CatalogSubmission.AssetKind, ct)
            ?? throw new CatalogDeferredException("The photo that was handed in is gone. Submit it again.");
        byte[] submitted;
        try { submitted = await ReadAsync(asset.BlobName, ct); }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404) { throw new CatalogDeferredException("The photo that was handed in is gone. Submit it again."); }

        var sources = await CatalogSourcesAsync(garment, null, ct);
        var candidates = sources.Count > 1 ? await ClassifyAsync(sources, ct) : sources.Select(s => s.Candidate).ToList();
        var ranked = CatalogReferences.Rank(candidates);
        if (ranked.Count == 0) throw new CatalogDeferredException("There's no photo that clearly shows this piece to check it against. Add one first.");
        var byId = sources.ToDictionary(s => s.Candidate.AssetId);
        var references = ranked.Select(c => byId[c.AssetId] with { Candidate = c }).ToList();
        var style = CatalogStyles.For(garment.Category, garment.Name);
        var item = new CatalogItem(garment.Category, garment.Name, garment.Color, garment.Pattern, garment.Brand, revision.Presentation);
        var sibling = await SiblingAsync(garment, ct);
        var studio = new HttpCatalogStudio(this, config, budget, http, logger, references, item, style, sibling?.Bytes, submitted);
        await ReportAsync(jobId, "Checking", 40, ct);
        CatalogOutcome outcome;
        try
        {
            outcome = await CatalogRun.RunAsync(studio, feedback => CatalogPrompt.Build(item, style, references[0].Candidate.Shop, studio.ImageCount, null, feedback, studio.HasSibling),
                () => false, ct, maxAttempts: 1, blocks: CatalogRun.BlocksHandedIn);
        }
        catch (UnsupportedPhotoException ex) { throw new CatalogDeferredException(ex.Message); }
        // ChatGPT is waiting on the answer and can submit again, so a hiccup turns it down instead of retrying the job later.
        catch (Exception ex) when (ex is not OperationCanceledException and not CatalogDeferredException)
        {
            logger.LogWarning(ex, "Couldn't check the submitted catalog photo for garment {GarmentId}", garment.Id);
            throw new CatalogDeferredException("It couldn't be checked right now. Submit it again in a few minutes.");
        }
        logger.LogInformation("Submitted catalog photo for garment {GarmentId}: {Result}", garment.Id,
            outcome.Image is null ? "rejected" : !outcome.Reviewed ? "not checked" : outcome.Problems.Count > 0 ? "accepted with minor differences" : "passed");
        if (outcome.Image is null) throw new CatalogDeferredException(Clip(CatalogRun.Describe(outcome.Problems)));
        // Nothing unchecked is applied: without the visual check it can't be told apart from a wrong item.
        if (!outcome.Reviewed) throw new CatalogDeferredException("It couldn't be checked right now. Submit it again in a few minutes.");

        await ReportAsync(jobId, "Framing", 90, ct);
        using var image = Imaging.Load(outcome.Image);
        var (staged, layout) = Imaging.Stage(image, options, style.Accessory);
        var check = outcome.Problems.Count > 0
            ? $"Checked against the originals; small differences left: {CatalogRun.Describe(outcome.Problems).ToLowerInvariant()}."
            : "Checked against the originals.";
        return new CatalogResult(staged, $"AI catalog photo made in ChatGPT, kept as it was made. {check} {layout}".Replace("  ", " ").Replace("  ", " "), CatalogMethod.Generated);
    }

    private static string Clip(string s) => s.Length <= 500 ? s : s[..497] + "...";

    // The shop photo the piece now shows, with its background cut out. A photo that can't be cut out cleanly (a model,
    // a busy scene) isn't redrawn: the shop photo keeps showing as it is, and a redo can still make an AI version.
    private async Task<CatalogResult> ShopCutoutAsync(Garment garment, Guid assetId, EditOptions options, CancellationToken ct)
    {
        var asset = await db.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == assetId && m.GarmentId == garment.Id && m.Kind == "listing", ct)
            ?? db.Media.Local.FirstOrDefault(m => m.Id == assetId && m.GarmentId == garment.Id && m.Kind == "listing")
            ?? throw new CatalogDeferredException("the shop photo is gone");
        byte[] bytes;
        try { bytes = await ReadAsync(asset.BlobName, ct); }
        catch (Azure.RequestFailedException ex) when (ex.Status == 404) { throw new CatalogDeferredException("the shop photo is gone"); }
        using var photo = Imaging.Load(bytes);
        var source = new CatalogSource(new CatalogCandidate(asset.Id, true, photo.Width, photo.Height, false), asset, bytes);
        try
        {
            return TryShopPhoto(source, options, "The shop's product photo, cut out.")
                ?? throw new CatalogDeferredException("the shop photo's background can't be cut out cleanly");
        }
        catch (UnsupportedPhotoException ex) { throw new CatalogDeferredException(ex.Message); }
    }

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

    private sealed record SiblingSource(Guid GarmentId, string? Color, byte[] Bytes);

    // Another colorway of the same product whose AI catalog photo passed, to copy its layout and construction from.
    private async Task<SiblingSource?> SiblingAsync(Garment garment, CancellationToken ct)
    {
        if (await CatalogSources.SiblingAsync(db, garment, ct) is not { } pick) return null;
        var asset = await db.Media.AsNoTracking().FirstOrDefaultAsync(m => m.Id == pick.AssetId, ct);
        if (asset is null) return null;
        try { return new SiblingSource(pick.GarmentId, pick.Color, Imaging.ToPng(await ReadAsync(asset.BlobName, ct), Plate)); }
        catch (Exception ex) when (ex is Azure.RequestFailedException or UnsupportedPhotoException) { return null; }
    }

    // Writes what the job is doing for the progress bar. Best effort: a missed update never fails the photo.
    private async Task ReportAsync(Guid? jobId, string stage, int percent, CancellationToken ct)
    {
        if (jobId is not { } id) return;
        try
        {
            await db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Stage, stage).SetProperty(j => j.Progress, percent), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Couldn't report progress for job {JobId}", id);
        }
    }

    // The references, in the order CatalogSources sets for both the worker and ChatGPT's brief.
    private async Task<List<CatalogSource>> CatalogSourcesAsync(Garment garment, HashSet<Guid>? colorway, CancellationToken ct)
    {
        var media = await db.Media.AsNoTracking()
            .Where(m => m.GarmentId == garment.Id && (m.Kind == "original" || m.Kind == "view" || m.Kind == "listing"))
            .ToListAsync(ct);
        // Shop photos the redo just stored aren't saved until the job finishes.
        media = media.Concat(db.ChangeTracker.Entries<MediaAsset>()
                .Where(e => e.State == EntityState.Added && e.Entity.GarmentId == garment.Id && e.Entity.Kind == "listing").Select(e => e.Entity)).ToList();
        var ordered = CatalogSources.Order(garment, media, colorway);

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
        List<CatalogSource> references, CatalogItem item, CatalogStyle style, byte[]? sibling, byte[]? submitted = null) : ICatalogStudio
    {
        // A photo made elsewhere stands in for the image model's one attempt.
        private byte[]? _submitted = submitted;
        private readonly bool _handedIn = submitted is not null;
        private const int BusyRetries = 3;
        // The image deployment's rate limit is low, so jobs running side by side take turns instead of tripping it.
        private static readonly SemaphoreSlim ImageGate = new(1, 1);
        // Set once the image deployment turns down transparent output; the result is cut out here instead.
        private static bool _opaqueOnly;
        // With a sibling, two of the piece's own photos and the sibling last.
        private readonly List<byte[]> _pngs = references.Take(sibling is null ? CatalogReferences.MaxReferences : 2)
            .Select(r => Imaging.ToPng(r.Bytes)).Concat(sibling is null ? [] : [sibling]).ToList();
        private readonly (GarmentColor? Color, double Lightness, string Source, byte[]? Bytes, bool Clean) _target = ColorTarget(references, item);
        private bool _textured;

        public bool HasSibling => sibling is not null;
        public int ImageCount => _pngs.Count;
        public string ColorNote => _target.Color is null ? "" : $"Color matched to {_target.Source}.";
        public string TextureNote => _textured ? "Fabric texture restored from the photo." : "";

        // The garment color the result is held to. A packshot's exposure is trustworthy, a phone photo's isn't, so brightness follows it less.
        private static (GarmentColor?, double, string, byte[]?, bool) ColorTarget(List<CatalogSource> references, CatalogItem item)
        {
            if (CatalogReferences.ColorTarget(references.Select(r => r.Candidate).ToList()) is not { } pick) return (null, 0, "", null, false);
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
            return (color, pick.Shop || clean ? 1.0 : 0.5, label, source.Bytes, clean);
        }

        public async Task<byte[]?> GenerateAsync(string prompt, CancellationToken ct)
        {
            if (_handedIn)
            {
                if (_submitted is not { } handedIn) return null;
                _submitted = null;
                using var raw = Imaging.Load(handedIn);
                return Finish(raw);
            }
            if (!await budget.TryUseAsync(AiKind.Image, ct)) return null;
            for (var attempt = 0; ; attempt++)
            {
                using var form = new MultipartFormDataContent();
                form.Add(new StringContent(config["Cloakroom:Ai:ImageModel"] ?? "gpt-image-1"), "model");
                form.Add(new StringContent(prompt), "prompt");
                form.Add(new StringContent(style.Size), "size");
                form.Add(new StringContent("medium"), "quality");
                var transparent = !_opaqueOnly;
                if (transparent)
                {
                    form.Add(new StringContent("transparent"), "background");
                    form.Add(new StringContent("png"), "output_format");
                }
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
                    using var raw = Imaging.Load(Convert.FromBase64String(b64));
                    return Finish(raw);
                }
                var status = (int)response.StatusCode;
                if (transparent && response.StatusCode == HttpStatusCode.BadRequest
                    && (await response.Content.ReadAsStringAsync(ct)).Contains("background", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogInformation("The image deployment doesn't take a transparent background; cutting results out instead");
                    _opaqueOnly = true;
                    attempt--;
                    continue;
                }
                logger.LogWarning("Catalog image request failed with {Status}", status);
                // Busy or briefly down: wait as asked, a few times, within the same allowance. After that the job retries later.
                if (PhotoFailures.IsTransientStatus(status))
                {
                    var retryAfter = response.Headers.RetryAfter?.Delta
                        ?? (response.Headers.RetryAfter?.Date is { } until ? until - DateTimeOffset.UtcNow : null);
                    if (attempt >= BusyRetries) throw new ImageServiceBusyException(response.StatusCode, retryAfter);
                    await Task.Delay(PhotoFailures.InJobDelay(attempt, retryAfter), ct);
                    continue;
                }
                // A refusal (for example the provider's safety filter) won't change on retry.
                throw new UnsupportedPhotoException("Couldn't make a catalog photo: the image service turned this photo down. Keep the original or try another photo.");
            }
        }

        // The same fixes for every candidate: cut out (even when the service was asked for transparency, it can leave a
        // backdrop or a shadow behind), color held to the reference, and the fabric's texture brought back.
        private byte[] Finish(Photo raw)
        {
            using var photo = Imaging.Matte(raw);
            // ChatGPT's photo is used as it was made: only its background comes off.
            if (_handedIn) return photo.Encode(PhotoFormat.Png);
            if (_target.Color is { } target && ColorFidelity.Match(photo, target, _target.Lightness) is { } change)
                logger.LogInformation("Catalog photo color matched to {Source} ({Balance}, {Confident}): ΔE {Before:0.0} to {After:0.0}",
                    _target.Source, target.Balance, change.Confident ? "confident" : "gentle", change.Before, change.After);
            if (_target.Bytes is { } referenceBytes)
            {
                using var reference = Imaging.Load(referenceBytes);
                var texture = TextureFidelity.Restore(photo, reference, _target.Clean);
                if (texture.Applied)
                {
                    _textured = true;
                    logger.LogInformation("Catalog photo texture restored: detail {Generated:0.0} to reference {Reference:0.0}", texture.Generated, texture.Reference);
                }
            }
            return photo.Encode(PhotoFormat.Png);
        }

        public CatalogMetrics Inspect(byte[] image)
        {
            using var photo = Imaging.Load(image);
            var m = Imaging.Inspect(photo);
            // Only a clear reference color is held against the result; an unclear one was corrected gently and isn't judged.
            var delta = !_handedIn && _target.Color is { } target ? ColorFidelity.Difference(photo, target, _target.Lightness) : null;
            return m.Alpha is { } alpha
                ? new CatalogMetrics(m.PlateDistance, m.BorderSpread, m.Coverage, m.Found, m.TouchesEdge, delta, true, alpha.Fragments, alpha.Holes, alpha.Halo, alpha.Haze)
                : new CatalogMetrics(m.PlateDistance, m.BorderSpread, m.Coverage, m.Found, m.TouchesEdge, delta);
        }

        public async Task<CatalogVerdict?> ReviewAsync(byte[] image, CancellationToken ct)
        {
            var (endpoint, key, model) = (config["Cloakroom:Ai:Endpoint"], config["Cloakroom:Ai:Key"], config["Cloakroom:Ai:Model"]);
            if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model)) return null;
            if (!await budget.TryUseAsync(AiKind.Text, ct)) return null;
            var content = new List<object> { new { type = "text", text = CatalogReview.UserText(item) } };
            foreach (var (reference, index) in references.Take(sibling is null ? references.Count : 2).Select((r, i) => (r, i)))
            {
                var kind = CatalogReferences.IsOfficial(reference.Candidate) ? " (official product photo, same colorway)" : reference.Candidate.Shop ? " (shop photo)" : "";
                content.Add(new { type = "text", text = $"Reference {index + 1}{kind}:" });
                content.Add(DataUrl(reference.Bytes, 768));
            }
            if (sibling is not null)
            {
                // The person's own photo may hide details (a tucked drawcord, pockets); the same product's finished photo shows them.
                content.Add(new { type = "text", text = "The same product in another colorway, for construction only (its details, like drawcords and pockets, are real for this piece too; ignore its color):" });
                content.Add(DataUrl(sibling, 512));
            }
            content.Add(new { type = "text", text = "Candidate catalog photo:" });
            content.Add(DataUrl(image, 1024));
            var answer = await owner.ChatAsync(endpoint!, key!, model!, CatalogReview.SystemPrompt, content, ct);
            return answer is null ? null : CatalogReview.Parse(answer);
        }
    }
}

// No catalog photo can be made for a new piece right now (no AI, or over this month's allowance). It keeps its original photo.
public sealed class CatalogDeferredException(string reason) : Exception(reason);
