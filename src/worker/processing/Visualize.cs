using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

public sealed partial class JobProcessor
{
    private const string TryOnPrompt =
        "Show the person in the first photo wearing the garments from the other photos. Keep their face, body, pose and the background unchanged. " +
        "Match each garment's color, pattern and fabric as closely as possible. Don't add garments, logos or text.";

    private async Task VisualizeAsync(Job job, CancellationToken ct)
    {
        var preview = await db.Visualizations.FirstOrDefaultAsync(v => v.Id == job.VisualizationId, ct);
        if (preview is null) return;
        preview.Status = "processing";
        await db.SaveChangesAsync(ct);

        var portrait = await db.Media.FirstOrDefaultAsync(m => m.Id == preview.PortraitAssetId, ct)
            ?? throw new UnsupportedPhotoException("The portrait was deleted.");
        var garments = await db.Garments.Where(g => preview.GarmentIds.Contains(g.Id)).ToListAsync(ct);
        var pieces = new List<byte[]>();
        foreach (var g in preview.GarmentIds.Select(id => garments.FirstOrDefault(x => x.Id == id)).OfType<Garment>())
        {
            var assetId = g.DisplayAssetId ?? g.OriginalAssetId;
            if (assetId is null || await db.Media.FirstOrDefaultAsync(m => m.Id == assetId, ct) is not { } asset || !MediaPolicy.IsWebImage(asset.ContentType)) continue;
            pieces.Add(await ReadAsync(asset.BlobName, ct));
        }
        if (pieces.Count == 0) throw new UnsupportedPhotoException("None of the chosen pieces have a photo yet.");
        var portraitBytes = await ReadAsync(portrait.BlobName, ct);

        byte[] result;
        string notes;
        if (preview.Mode == "tryon")
        {
            result = await TryOnAsync(preview, portraitBytes, pieces, ct);
            notes = "An AI preview. Fit, drape and exact color can differ from the real thing.";
        }
        else
        {
            using var board = Imaging.LookBoard(portraitBytes, pieces);
            using var ms = new MemoryStream();
            await Imaging.SaveJpegAsync(board, ms, ct);
            result = ms.ToArray();
            notes = "Your photo beside the pieces. It shows colors together, not how they fit.";
        }

        if (!await HasRoomAsync(result.Length, "preview", ct)) throw new UnsupportedPhotoException(StorageLimit.Full);
        var stored = await StoreAsync(preview.OwnerId, null, "visualization", result, null, ct);
        preview.ResultAssetId = stored.Id;
        preview.Status = "ready";
        preview.Notes = notes;
    }

    private async Task<byte[]> TryOnAsync(Visualization preview, byte[] portrait, List<byte[]> pieces, CancellationToken ct)
    {
        var endpoint = config["Cloakroom:Ai:ImageEndpoint"];
        var key = config["Cloakroom:Ai:ImageKey"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key))
            throw new UnsupportedPhotoException("Try-on previews aren't set up. Make a look board instead.");

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(config["Cloakroom:Ai:ImageModel"] ?? "gpt-image-1"), "model");
        form.Add(new StringContent(TryOnPrompt), "prompt");
        var images = new List<byte[]> { portrait };
        images.AddRange(pieces);
        for (var i = 0; i < images.Count; i++)
        {
            var part = new ByteArrayContent(Imaging.ToPng(images[i]));
            part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(part, "image[]", $"image{i}.png");
        }

        // Permission was checked when the preview was queued, but it can be withdrawn while it waits.
        // Check again right before anything leaves Cloakroom.
        var allowed = !await db.StyleProfiles.AsNoTracking().Where(p => p.OwnerId == preview.OwnerId).Select(p => p.AiOptOut).FirstOrDefaultAsync(ct);
        if (!allowed)
            throw new UnsupportedPhotoException("AI processing was turned off, so nothing was sent to the image provider. Turn it on in Settings to try again, or make a look board.");
        if (!await db.Visualizations.AsNoTracking().AnyAsync(v => v.Id == preview.Id, ct))
            throw new UnsupportedPhotoException("The preview was deleted.");
        // Over the monthly cap the preview fails once with a plain reason. It isn't retried, so nothing loops.
        if (!await budget.TryUseAsync(AiKind.Image, ct))
            throw new UnsupportedPhotoException(AiBudget.PausedMessage + " Make a look board instead.");

        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/images/edits") { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        using var response = await http.CreateClient("images").SendAsync(request, ct);
        if (!response.IsSuccessStatusCode)
        {
            logger.LogWarning("Try-on request failed with {Status}", (int)response.StatusCode);
            throw new UnsupportedPhotoException("The image provider couldn't make a try-on preview. Try a look board, or try again later.");
        }

        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        var b64 = doc.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString()
            ?? throw new UnsupportedPhotoException("The image provider returned no image.");
        Photo image;
        try { image = Imaging.Decode(Convert.FromBase64String(b64)); }
        catch (Exception ex) when (ex is UnsupportedPhotoException or FormatException)
        {
            throw new UnsupportedPhotoException("The image provider returned an image that couldn't be read. Try a look board instead.");
        }
        using var _ = image;
        using var ms = new MemoryStream();
        await Imaging.SaveJpegAsync(image, ms, ct);
        return ms.ToArray();
    }
}

