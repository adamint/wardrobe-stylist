using System.Text.Json;

namespace Cloakroom;

// Tokens an image draw used, as the provider reported them.
public sealed record ImageUsage(long ImageIn, long TextIn, long ImageOut, long TextOut)
{
    // Reads either shape: MAI's {num_input_image_tokens, num_input_text_tokens, num_output_tokens}, or the OpenAI-style
    // {input_tokens_details: {image_tokens, text_tokens}, output_tokens_details: {...}}. Null when there's no usage.
    public static ImageUsage? Parse(JsonElement response)
    {
        if (response.ValueKind != JsonValueKind.Object || !response.TryGetProperty("usage", out var u) || u.ValueKind != JsonValueKind.Object) return null;
        static long Read(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.TryGetInt64(out var n) ? n : 0;
        if (u.TryGetProperty("num_output_tokens", out _) || u.TryGetProperty("num_input_image_tokens", out _))
            return new ImageUsage(Read(u, "num_input_image_tokens"), Read(u, "num_input_text_tokens"), Read(u, "num_output_tokens"), 0);
        var input = u.TryGetProperty("input_tokens_details", out var i) ? i : default;
        var output = u.TryGetProperty("output_tokens_details", out var o) ? o : default;
        return output.ValueKind == JsonValueKind.Object || input.ValueKind == JsonValueKind.Object
            ? new ImageUsage(Read(input, "image_tokens"), Read(input, "text_tokens"), Read(output, "image_tokens"), Read(output, "text_tokens"))
            // Without details the input is mostly the images and the output is the picture.
            : new ImageUsage(Read(u, "input_tokens"), 0, Read(u, "output_tokens"), 0);
    }
}

// Azure's global prices for the image models try-ons use, in US dollars per million tokens.
public static class ImagePrices
{
    private sealed record Price(decimal ImageIn, decimal TextIn, decimal ImageOut, decimal TextOut);

    private static Price? Of(string? model)
    {
        var m = (model ?? "").Trim().ToLowerInvariant();
        if (m.Contains("mai-image-2.7-flash")) return new(2.50m, 1.75m, 10m, 0m);
        if (m.Contains("mai-image-2.7")) return new(8m, 5m, 34m, 0m);
        if (m.Contains("gpt-image-1.5") && !m.Contains("mini")) return new(8m, 5m, 32m, 10m);
        return null;
    }

    // What a draw cost, or null for a model whose prices aren't known here.
    public static decimal? Cost(string? model, ImageUsage usage)
    {
        if (Of(model) is not { } p) return null;
        var cost = (usage.ImageIn * p.ImageIn + usage.TextIn * p.TextIn + usage.ImageOut * p.ImageOut + usage.TextOut * p.TextOut) / 1_000_000m;
        return Math.Round(cost, 4);
    }
}
