using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

public sealed partial class JobProcessor
{
    // A try-on that isn't recognizably the person is drawn again, at most this many more times, and the closest kept.
    private const int TryOnRetries = 2;

    private sealed record TryOnPiece(string Name, bool BackView, byte[] Bytes, string? Details = null);

    private async Task VisualizeAsync(Job job, CancellationToken ct)
    {
        var preview = await db.Visualizations.FirstOrDefaultAsync(v => v.Id == job.VisualizationId, ct);
        if (preview is null) return;
        preview.Status = "processing";
        await db.SaveChangesAsync(ct);

        var portrait = await db.Media.FirstOrDefaultAsync(m => m.Id == preview.PortraitAssetId, ct)
            ?? throw new UnsupportedPhotoException("The portrait was deleted.");
        var angle = PortraitViews.NormalizeAngle(preview.View) ?? PortraitViews.Of(portrait.View);
        var pieces = await PiecesAsync(preview, angle, ct);
        if (pieces.Count == 0) throw new UnsupportedPhotoException("None of the chosen pieces have a photo yet.");

        byte[] result;
        string notes;
        if (preview.Mode == "tryon")
        {
            byte[]? shown = null;
            (result, notes) = await TryOnAsync(preview, angle, pieces, ct, async draft =>
            {
                // The first draw shows right away; a better one replaces it while the likeness is checked again.
                if (!await HasRoomAsync(draft.Length, "preview", ct)) return;
                await ShowAsync(preview, draft, "A first look. Checking the likeness, and drawing it again if something's off.", ct);
                shown = draft;
            });
            if (shown is not null && ReferenceEquals(shown, result))
            {
                preview.Status = "ready";
                preview.Notes = notes.Length > 500 ? notes[..499] + "…" : notes;
                return;
            }
        }
        else
        {
            using var board = Imaging.LookBoard(await ReadAsync(portrait.BlobName, ct), pieces.Select(p => p.Bytes).ToList());
            using var ms = new MemoryStream();
            await Imaging.SaveJpegAsync(board, ms, ct);
            result = ms.ToArray();
            notes = "Your photo beside the pieces. It shows colors together, not how they fit.";
        }

        if (!await HasRoomAsync(result.Length, "preview", ct)) throw new UnsupportedPhotoException(StorageLimit.Full);
        await ReplaceResultAsync(preview, result, ct);
        preview.Status = "ready";
        preview.Notes = notes.Length > 500 ? notes[..499] + "…" : notes;
    }

    // Saves a draft as the preview's picture now, while the job keeps working. It's committed at once, so the upload no
    // longer counts as this attempt's to discard.
    private async Task ShowAsync(Visualization preview, byte[] image, string notes, CancellationToken ct)
    {
        var stored = await ReplaceResultAsync(preview, image, ct);
        preview.Notes = notes;
        await db.SaveChangesAsync(ct);
        _uploaded.Remove(stored.BlobName);
    }

    private async Task<MediaAsset> ReplaceResultAsync(Visualization preview, byte[] image, CancellationToken ct)
    {
        var stored = await StoreAsync(preview.OwnerId, null, "visualization", image, null, ct);
        if (preview.ResultAssetId is { } old && await db.Media.FirstOrDefaultAsync(m => m.Id == old, ct) is { } previous) await DropAsync(previous);
        preview.ResultAssetId = stored.Id;
        return stored;
    }

    // One photo per piece: its back view when the person is seen from behind and the piece has one, else its catalog photo.
    private async Task<List<TryOnPiece>> PiecesAsync(Visualization preview, string angle, CancellationToken ct)
    {
        var garments = await db.Garments.Where(g => preview.GarmentIds.Contains(g.Id)).ToListAsync(ct);
        var pieces = new List<TryOnPiece>();
        foreach (var g in preview.GarmentIds.Select(id => garments.FirstOrDefault(x => x.Id == id)).OfType<Garment>())
        {
            MediaAsset? asset = null;
            if (angle == PortraitViews.Back)
                asset = await db.Media.Where(m => m.GarmentId == g.Id && (m.Kind == "view" || m.Kind == "original") && m.View == "back")
                    .OrderByDescending(m => m.CreatedAt).FirstOrDefaultAsync(ct);
            var back = asset is not null && MediaPolicy.IsWebImage(asset.ContentType);
            if (!back)
            {
                var assetId = g.DisplayAssetId ?? g.OriginalAssetId;
                asset = assetId is null ? null : await db.Media.FirstOrDefaultAsync(m => m.Id == assetId, ct);
            }
            if (asset is null || !MediaPolicy.IsWebImage(asset.ContentType)) continue;
            pieces.Add(new TryOnPiece(g.Name, back, await ReadAsync(asset.BlobName, ct),
                TryOnGarment.DetailsOf(g.Category, g.Color, g.Pattern, g.Fabric, g.Fit, g.FitNotes)));
        }
        return pieces;
    }

    // A new picture of the person from the chosen angle, drawn from all their portraits rather than by editing one photo,
    // then checked against their face close-up and a full-length photo. A miss is drawn again with what was off.
    private async Task<(byte[] Image, string Notes)> TryOnAsync(Visualization preview, string angle, List<TryOnPiece> pieces, CancellationToken ct,
        Func<byte[], Task>? showDraft = null)
    {
        var endpoint = config["Cloakroom:Ai:ImageEndpoint"];
        var key = config["Cloakroom:Ai:ImageKey"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key))
            throw new UnsupportedPhotoException("Try-on previews aren't set up. Make a look board instead.");

        var portraits = await db.Media.Where(m => m.OwnerId == preview.OwnerId && m.Kind == "portrait").ToListAsync(ct);
        var references = PortraitViews.References(portraits, angle);
        var people = new List<(string View, byte[] Bytes)>();
        foreach (var r in references) people.Add((PortraitViews.Of(r.View), await ReadAsync(r.BlobName, ct)));
        if (people.All(p => p.View == PortraitViews.Face))
            throw new UnsupportedPhotoException("Add a full-length photo of you. A face close-up helps with likeness, but it can't show the pieces on you.");

        var labels = people.Select(p => new TryOnReference(p.View)).ToList();
        var garmentLabels = pieces.Select(p => new TryOnGarment(p.Name, p.BackView, p.Details)).ToList();
        var measurements = await db.StyleProfiles.AsNoTracking().Where(p => p.OwnerId == preview.OwnerId).Select(p => p.Measurements).FirstOrDefaultAsync(ct);
        var body = measurements is { Count: > 0 } ? string.Join(", ", measurements.Where(m => !string.IsNullOrWhiteSpace(m.Value)).Select(m => $"{m.Name} {m.Value}")) : null;
        var images = people.Select(p => Imaging.ToPng(p.Bytes, new Rgba(255, 255, 255)))
            .Concat(pieces.Select(p => Imaging.ToPng(p.Bytes, new Rgba(255, 255, 255)))).ToList();

        byte[]? best = null;
        TryOnCheck? bestCheck = null;
        string? fix = null;
        for (var attempt = 0; attempt <= TryOnRetries; attempt++)
        {
            // Permission was checked when the preview was queued, but it can be withdrawn while it waits or between tries.
            // Check again right before anything leaves Cloakroom.
            var allowed = !await db.StyleProfiles.AsNoTracking().Where(p => p.OwnerId == preview.OwnerId).Select(p => p.AiOptOut).FirstOrDefaultAsync(ct);
            if (!allowed)
            {
                if (best is not null) break;
                throw new UnsupportedPhotoException("AI processing was turned off, so nothing was sent to the image provider. Turn it on in Settings to try again, or make a look board.");
            }
            if (!await db.Visualizations.AsNoTracking().AnyAsync(v => v.Id == preview.Id, ct))
                throw new UnsupportedPhotoException("The preview was deleted.");
            // Over the monthly cap the preview fails once with a plain reason, or keeps the closest try so far. It isn't retried, so nothing loops.
            if (!await budget.TryUseAsync(AiKind.Image, ct))
            {
                if (best is not null) break;
                throw new UnsupportedPhotoException(AiBudget.PausedMessage + " Make a look board instead.");
            }

            byte[] image;
            try { image = await DrawTryOnAsync(endpoint, key, TryOnPrompt.Build(angle, labels, garmentLabels, fix, body), images, ct); }
            catch (UnsupportedPhotoException) when (best is not null) { break; }

            var check = await CheckTryOnAsync(image, people, pieces, ct);
            if (check is null)
            {
                // Nothing to judge by, so drawing again would be a guess. Keep the best checked try, else this one.
                if (bestCheck is null) best = image;
                break;
            }
            if (TryOnCheck.Better(check, bestCheck)) (best, bestCheck) = (image, check);
            if (check.Passed) break;
            fix = check.Problems;
            // Another draw takes about a minute, so the best one so far shows meanwhile.
            if (attempt < TryOnRetries && showDraft is not null && ReferenceEquals(best, image)) await showDraft(image);
        }

        const string Preview = "An AI preview drawn from your portraits. Fit, drape and exact color can differ from the real thing.";
        var notes = bestCheck switch
        {
            { Passed: true } => Preview,
            null => $"{Preview} Likeness couldn't be checked, so compare it with your photos.",
            var miss => $"{Preview} Likeness couldn't be confirmed after {TryOnRetries + 1} tries{(string.IsNullOrWhiteSpace(miss.Problems) ? "" : $" ({miss.Problems.TrimEnd('.')})")}. Treat it as a rough idea.",
        };
        return (best!, notes);
    }

    private async Task<byte[]> DrawTryOnAsync(string endpoint, string key, string prompt, List<byte[]> images, CancellationToken ct)
    {
        // Try-ons can use a higher-fidelity model than catalog photos, since likeness matters most here.
        var model = config["Cloakroom:Ai:TryOnModel"] is { Length: > 0 } tryOn ? tryOn : config["Cloakroom:Ai:ImageModel"] ?? "gpt-image-1";
        var fidelity = TryOnPrompt.Fidelity(model);
        for (var attempt = 0; ; attempt++)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(model), "model");
            form.Add(new StringContent(prompt), "prompt");
            form.Add(new StringContent("1024x1536"), "size");
            form.Add(new StringContent("high"), "quality");
            if (fidelity is not null) form.Add(new StringContent(fidelity), "input_fidelity");
            for (var i = 0; i < images.Count; i++)
            {
                var part = new ByteArrayContent(images[i]);
                part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                form.Add(part, "image[]", $"image{i + 1}.png");
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/images/edits") { Content = form };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
            using var response = await http.CreateClient("images").SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                // A deployment that doesn't take input_fidelity says so; the same request goes again without it.
                if (fidelity is not null && attempt == 0 && response.StatusCode == HttpStatusCode.BadRequest
                    && (await response.Content.ReadAsStringAsync(ct)).Contains("input_fidelity", StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogInformation("The image deployment doesn't take input_fidelity; drawing the try-on without it");
                    fidelity = null;
                    continue;
                }
                logger.LogWarning("Try-on request failed with {Status}", (int)response.StatusCode);
                throw new UnsupportedPhotoException("Couldn't make a try-on preview. Try a look board, or try again later.");
            }

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            var b64 = doc.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString()
                ?? throw new UnsupportedPhotoException("The try-on preview came back empty. Try again.");
            Photo image;
            try { image = Imaging.Decode(Convert.FromBase64String(b64)); }
            catch (Exception ex) when (ex is UnsupportedPhotoException or FormatException)
            {
                throw new UnsupportedPhotoException("The try-on image couldn't be read. Try a look board instead.");
            }
            using var _ = image;
            using var ms = new MemoryStream();
            await Imaging.SaveJpegAsync(image, ms, ct);
            return ms.ToArray();
        }
    }

    // The vision model compares the result with the face close-up and a full-length photo, and the pieces. Null when it
    // can't be asked (not set up, or over the allowance) or its answer can't be read.
    private async Task<TryOnCheck?> CheckTryOnAsync(byte[] result, List<(string View, byte[] Bytes)> people, List<TryOnPiece> pieces, CancellationToken ct)
    {
        var (endpoint, key, model) = (config["Cloakroom:Ai:Endpoint"], config["Cloakroom:Ai:Key"], config["Cloakroom:Ai:Model"]);
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model)) return null;
        if (!await budget.TryUseAsync(AiKind.Text, ct)) return null;
        var content = new List<object> { new { type = "text", text = "Image 1: the generated try-on." }, DataUrl(result, 1024) };
        var shown = people.Where(p => p.View == PortraitViews.Face).Take(1).Concat(people.Where(p => p.View != PortraitViews.Face).Take(1)).ToList();
        var n = 2;
        foreach (var p in shown)
        {
            content.Add(new { type = "text", text = $"Image {n++}: reference photo of the person, {(p.View == PortraitViews.Face ? "face close-up" : $"full length, {PortraitViews.Label(p.View)} view")}." });
            content.Add(DataUrl(p.Bytes, 1024));
        }
        foreach (var piece in pieces)
        {
            content.Add(new { type = "text", text = $"Image {n++}: garment, {piece.Name}{(string.IsNullOrWhiteSpace(piece.Details) ? "" : $" ({piece.Details})")}{(piece.BackView ? ", back view" : "")}." });
            content.Add(DataUrl(piece.Bytes, 512));
        }
        var check = TryOnCheck.Parse(await ChatAsync(endpoint!, key!, model!, TryOnCheck.Prompt, content, ct));
        if (check is not null)
            logger.LogInformation("Try-on check: same person {Same}, build {Build}, skin and hair {Skin}, garments {Garments}, score {Score}",
                check.SamePerson, check.Build, check.SkinAndHair, check.Garments, check.Score);
        return check;
    }
}
