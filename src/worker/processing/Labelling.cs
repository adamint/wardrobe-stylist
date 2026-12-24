using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Cloakroom.Worker;

// Optional labels from a vision model. Off unless ai-* is configured and the owner hasn't turned AI off;
// any failure leaves the rule-based labels as they are.
public sealed partial class JobProcessor
{
    private const int MaxLabelPhotos = 4;

    private async Task LabelWithAiAsync(Garment garment, Guid ownerId, CancellationToken ct)
    {
        var endpoint = config["Cloakroom:Ai:Endpoint"];
        var key = config["Cloakroom:Ai:Key"];
        var model = config["Cloakroom:Ai:Model"];
        if (string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model)) return;
        var allowed = !await db.StyleProfiles.AsNoTracking().Where(p => p.OwnerId == ownerId).Select(p => p.AiOptOut).FirstOrDefaultAsync(ct);
        if (!allowed) return;

        // The front first, then label and tag close-ups, which is where the size, brand and fabric are printed.
        var photos = await db.Media.AsNoTracking()
            .Where(m => m.GarmentId == garment.Id && (m.Kind == "original" || m.Kind == "view" || (m.Kind == "evidence" && m.View == "tag")))
            .OrderBy(m => m.CreatedAt).ToListAsync(ct);
        var ordered = photos.Where(m => m.Kind == "original")
            // Newest tags first, so one added later is always read.
            .Concat(photos.Where(m => m.View is "label" or "tag").OrderByDescending(m => m.CreatedAt))
            .Concat(photos.Where(m => m.Kind == "view" && m.View is not ("label" or "tag")))
            .DistinctBy(m => m.Id).Take(MaxLabelPhotos).ToList();
        if (ordered.Count == 0) return;
        // Over the monthly cap the draft keeps its rule-based labels, the same as with no model set up.
        if (!await budget.TryUseAsync(AiKind.Text, ct)) return;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(60));
            var content = new List<object> { new { type = "text", text = LabelAi.UserText(garment.IntakeDetails, garment.Category) } };
            foreach (var (photo, index) in ordered.Select((p, i) => (p, i)))
            {
                using var image = Imaging.Load(await ReadAsync(photo.BlobName, timeout.Token));
                using var small = image.ResizeToFit(1024, 1024);
                var view = photo.Kind == "original" ? "front" : photo.View ?? "other view";
                content.Add(new { type = "text", text = $"Photo {index + 1}: {view}" });
                content.Add(new { type = "image_url", image_url = new { url = "data:image/jpeg;base64," + Convert.ToBase64String(small.Encode(PhotoFormat.Jpeg, 85)) } });
            }

            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint.TrimEnd('/') + "/chat/completions");
            request.Headers.Authorization = new("Bearer", key);
            request.Content = JsonContent.Create(new
            {
                model,
                response_format = new { type = "json_object" },
                messages = new object[]
                {
                    new { role = "system", content = LabelAi.SystemPrompt },
                    new { role = "user", content },
                },
            });
            using var response = await http.CreateClient("images").SendAsync(request, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                logger.LogInformation("Labeling model returned {Status} for garment {GarmentId}", (int)response.StatusCode, garment.Id);
                return;
            }
            using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync(timeout.Token));
            var answer = doc.RootElement.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "{}";
            LabelAi.Apply(garment, answer, garment.IntakeDetails);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogInformation("Labeling model unavailable for garment {GarmentId}: {Message}", garment.Id, ex.Message);
        }
    }

    // A tag photo added later: read it for the size and anything else printed on it.
    private async Task LabelAsync(Job job, CancellationToken ct)
    {
        var garment = await db.Garments.FirstOrDefaultAsync(g => g.Id == job.GarmentId, ct);
        if (garment is null) return;
        await LabelWithAiAsync(garment, job.OwnerId, ct);
        garment.UpdatedAt = DateTimeOffset.UtcNow;
    }
}
