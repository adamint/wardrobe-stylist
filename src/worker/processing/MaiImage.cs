using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

namespace Cloakroom.Worker;

// The image service turned the request down for its content. Falling back to another model wouldn't help.
public sealed class TryOnRefusedException(string message) : Exception(message);

public sealed record TryOnDraw(byte[] Image, string Model, long Milliseconds, ImageUsage? Usage);

public sealed partial class JobProcessor
{
    // MAI-Image takes at most this many input images: the person's photos, then one garment sheet.
    private const int MaiMaxImages = 5;

    private sealed record MaiConfig(string Endpoint, string Key, string Model);

    private MaiConfig? MaiSettings()
    {
        var (endpoint, key, model) = (config["Cloakroom:Ai:MaiEndpoint"], config["Cloakroom:Ai:MaiKey"], config["Cloakroom:Ai:MaiModel"]);
        return string.IsNullOrWhiteSpace(endpoint) || string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(model) ? null : new(endpoint.Trim(), key.Trim(), model.Trim());
    }

    private async Task<TryOnDraw> DrawWithMaiAsync(MaiConfig mai, string prompt, List<byte[]> people, List<TryOnPiece> pieces, CancellationToken ct)
    {
        byte[] sheet;
        using (var board = Imaging.GarmentSheet(pieces.Take(TryOnLimits.MaxPieces).Select(p => p.Bytes).ToList())) sheet = board.Encode(PhotoFormat.Png);
        var images = people.Take(MaiMaxImages - 1).Append(sheet).ToList();

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent(mai.Model), "model");
        form.Add(new StringContent(prompt), "prompt");
        form.Add(new StringContent(Imaging.SheetWidth.ToString()), "width");
        form.Add(new StringContent(Imaging.SheetHeight.ToString()), "height");
        for (var i = 0; i < images.Count; i++)
        {
            var part = new ByteArrayContent(images[i]);
            part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
            form.Add(part, "image", $"image{i + 1}.png");
        }

        var clock = Stopwatch.StartNew();
        using var request = new HttpRequestMessage(HttpMethod.Post, mai.Endpoint.TrimEnd('/') + "/mai/v1/images/edits") { Content = form };
        request.Headers.Add("api-key", mai.Key);
        using var response = await http.CreateClient("images").SendAsync(request, ct);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
        {
            if (IsRefusal(response.StatusCode, text))
            {
                logger.LogWarning("MAI turned the try-on down with {Status}", (int)response.StatusCode);
                throw new TryOnRefusedException("The image service turned this try-on down. Try other photos or pieces, or make a look board.");
            }
            // Throttling (429) and server errors fall back like any other failure.
            throw new HttpRequestException($"MAI try-on request failed with {(int)response.StatusCode}", null, response.StatusCode);
        }

        using var doc = JsonDocument.Parse(text);
        var b64 = doc.RootElement.GetProperty("data")[0].GetProperty("b64_json").GetString()
            ?? throw new InvalidOperationException("MAI returned no image.");
        using var image = Imaging.Decode(Convert.FromBase64String(b64));
        return new TryOnDraw(image.Encode(PhotoFormat.Jpeg, 90), mai.Model, clock.ElapsedMilliseconds, ImageUsage.Parse(doc.RootElement));
    }

    // A client error that says the content was blocked. Throttling and anything else are ordinary failures.
    internal static bool IsRefusal(HttpStatusCode status, string body)
    {
        var code = (int)status;
        if (code is < 400 or >= 500 || status == HttpStatusCode.TooManyRequests) return false;
        return body.Contains("content_filter", StringComparison.OrdinalIgnoreCase) || body.Contains("content_policy", StringComparison.OrdinalIgnoreCase)
            || body.Contains("ResponsibleAIPolicyViolation", StringComparison.OrdinalIgnoreCase) || body.Contains("moderation", StringComparison.OrdinalIgnoreCase)
            || body.Contains("blocked", StringComparison.OrdinalIgnoreCase);
    }
}
