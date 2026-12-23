using System.Runtime.InteropServices;
using SkiaSharp;

namespace Cloakroom.Worker;

public sealed record PhotoAnalysis(string? ColorName, double ColorConfidence, string? Pattern, double PatternConfidence);

// A photo that can't be read is a permanent failure: retrying won't change the bytes.
public sealed class UnsupportedPhotoException(string message) : Exception(message);

public sealed record EditOptions(
    double Margin = 0.10,
    bool ReplaceBackground = true,
    double Brightness = 0,
    double Warmth = 0,
    int Rotate = 0,
    string Presentation = "flat",
    List<string>? Unsupported = null)
{
    // Plain-language revision requests map onto the edits this pipeline can actually make.
    // Anything it can't do is reported back instead of silently ignored.
    public static EditOptions Parse(string instruction, string presentation)
    {
        var text = instruction.ToLowerInvariant();
        var o = new EditOptions(Presentation: presentation, Unsupported: []);
        if (text.ContainsAny("looser", "more space", "more room", "zoom out", "wider")) o = o with { Margin = 0.18 };
        if (text.ContainsAny("tighter", "closer", "zoom in", "less space")) o = o with { Margin = 0.05 };
        if (text.ContainsAny("keep background", "original background", "no background", "don't change the background")) o = o with { ReplaceBackground = false };
        if (text.ContainsAny("brighter", "lighter", "too dark")) o = o with { Brightness = 0.12 };
        if (text.ContainsAny("darker", "too bright", "washed out")) o = o with { Brightness = -0.1 };
        if (text.ContainsAny("warmer", "too blue", "too cool")) o = o with { Warmth = 0.06 };
        if (text.ContainsAny("cooler", "too yellow", "too warm", "too orange")) o = o with { Warmth = -0.06 };
        if (text.ContainsAny("rotate left", "counterclockwise", "anticlockwise")) o = o with { Rotate = -90 };
        if (text.ContainsAny("rotate right", "clockwise") && !text.Contains("counter") && !text.Contains("anti")) o = o with { Rotate = 90 };
        if (text.ContainsAny("upside down", "rotate 180")) o = o with { Rotate = 180 };
        if (text.Contains("shaped")) o = o with { Presentation = "shaped" };
        if (text.Contains("flat")) o = o with { Presentation = "flat" };
        foreach (var (term, label) in new[] { ("crease", "reduce creases"), ("wrinkle", "reduce wrinkles"), ("straighten", "straighten the garment"), ("placket", "adjust the placket"), ("sleeve", "rearrange sleeves") })
        {
            if (text.Contains(term)) o.Unsupported!.Add(label);
        }
        return o;
    }
}

// One pixel, in the byte order the photo stores it. Colours are premultiplied by alpha, which only matters for
// transparent pixels: every decoded JPEG and every finished catalogue shot is opaque.
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Rgba(byte R, byte G, byte B, byte A = 255);

public enum PhotoFormat { Jpeg, Png }

// The worker's only image type. Callers never see the imaging library, so swapping it again touches this file only.
public sealed class Photo : IDisposable
{
    private static readonly SKSamplingOptions Smooth = new(SKCubicResampler.CatmullRom);
    internal static readonly SKSamplingOptions Exact = new(SKFilterMode.Nearest);
    private readonly SKBitmap _bitmap;

    internal Photo(SKBitmap bitmap) => _bitmap = bitmap;

    public Photo(int width, int height, Rgba fill)
    {
        _bitmap = new SKBitmap(Info(width, height));
        _bitmap.Erase(new SKColor(fill.R, fill.G, fill.B, fill.A));
    }

    public int Width => _bitmap.Width;
    public int Height => _bitmap.Height;
    internal SKBitmap Bitmap => _bitmap;

    // Rows are tightly packed, so pixel (x, y) is at y * Width + x.
    internal Span<Rgba> Pixels => MemoryMarshal.Cast<byte, Rgba>(_bitmap.GetPixelSpan());

    public Rgba GetPixel(int x, int y) => Pixels[y * Width + x];

    public Photo Clone() => new(_bitmap.Copy() ?? throw new InvalidOperationException("The photo couldn't be copied."));

    // Exactly this size, stretching if the proportions differ.
    public Photo Resize(int width, int height)
    {
        if (width == Width && height == Height) return Clone();
        var source = _bitmap;
        var owned = false;
        // Halve first so big reductions average every pixel instead of skipping most of them.
        while (source.Width >= width * 2 && source.Height >= height * 2)
        {
            var half = source.Resize(Info(source.Width / 2, source.Height / 2), new SKSamplingOptions(SKFilterMode.Linear))
                ?? throw new InvalidOperationException("The photo couldn't be resized.");
            if (owned) source.Dispose();
            source = half;
            owned = true;
        }
        var result = source.Resize(Info(width, height), Smooth) ?? throw new InvalidOperationException("The photo couldn't be resized.");
        if (owned) source.Dispose();
        return new Photo(result);
    }

    // Shrinks to fit inside the box, keeping proportions. Never enlarges.
    public Photo ResizeToFit(int maxWidth, int maxHeight)
    {
        if (Width <= maxWidth && Height <= maxHeight) return Clone();
        var scale = Math.Min(maxWidth / (double)Width, maxHeight / (double)Height);
        return Resize(Math.Max(1, (int)Math.Round(Width * scale)), Math.Max(1, (int)Math.Round(Height * scale)));
    }

    public Photo Crop(int x, int y, int width, int height)
    {
        var cropped = new SKBitmap(Info(width, height));
        using var canvas = new SKCanvas(cropped);
        canvas.Clear(SKColors.Transparent);
        canvas.DrawBitmap(_bitmap, -x, -y, Exact);
        return new Photo(cropped);
    }

    // Quarter turns only; positive is clockwise.
    public Photo Rotate(int degrees) => (((degrees % 360) + 360) % 360) switch
    {
        0 => Clone(),
        90 => new Photo(Imaging.Orient(_bitmap, SKEncodedOrigin.RightTop)),
        180 => new Photo(Imaging.Orient(_bitmap, SKEncodedOrigin.BottomRight)),
        270 => new Photo(Imaging.Orient(_bitmap, SKEncodedOrigin.LeftBottom)),
        _ => throw new ArgumentOutOfRangeException(nameof(degrees), "Only quarter turns are supported."),
    };

    public void Draw(Photo source, int x, int y)
    {
        using var canvas = new SKCanvas(_bitmap);
        canvas.DrawBitmap(source._bitmap, x, y, Exact);
    }

    public byte[] Encode(PhotoFormat format, int quality = 90)
    {
        using var data = format switch
        {
            PhotoFormat.Jpeg => _bitmap.PeekPixels().Encode(new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore)),
            _ => _bitmap.PeekPixels().Encode(SKPngEncoderOptions.Default),
        };
        return data?.ToArray() ?? throw new InvalidOperationException($"The photo couldn't be encoded as {format}.");
    }

    internal void Changed() => _bitmap.NotifyPixelsChanged();

    internal static SKImageInfo Info(int width, int height) => new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);

    public void Dispose() => _bitmap.Dispose();
}

public static class Imaging
{
    private static readonly Rgba Plate = new(0xEE, 0xE7, 0xDA);
    private static readonly Rgba Paper = new(0xFA, 0xF9, 0xF4);

    // About 7000 × 7000. A phone photo is 12 to 48 MP; anything bigger is a decompression bomb, not a garment.
    public const long MaxPixels = 50_000_000;

    private const string UnreadableMessage = "This photo format can't be processed here. The original is kept. Try a JPEG or PNG for a catalogue edit.";

    // Decodes a JPEG, PNG, WebP or the first frame of a GIF, as stored (no EXIF rotation).
    // The header is checked before any decoder runs, so the codec's other formats (BMP, ICO, WBMP, raw and the rest) stay unreachable.
    public static Photo Decode(byte[] bytes)
    {
        if (!IsAccepted(bytes)) throw new UnsupportedPhotoException(UnreadableMessage);
        var (bitmap, _) = DecodeBitmap(bytes);
        return new Photo(bitmap);
    }

    // Decodes, applies the camera's EXIF orientation and caps the working size. Originals stay untouched in storage.
    public static Photo Load(byte[] bytes)
    {
        if (!IsAccepted(bytes)) throw new UnsupportedPhotoException(UnreadableMessage);
        var (decoded, origin) = DecodeBitmap(bytes);
        var oriented = Orient(decoded, origin);
        if (!ReferenceEquals(oriented, decoded)) decoded.Dispose();
        var photo = new Photo(oriented);
        if (Math.Max(photo.Width, photo.Height) <= 2400) return photo;
        using (photo) return photo.ResizeToFit(2400, 2400);
    }

    private static bool IsAccepted(ReadOnlySpan<byte> h) =>
        h.Length >= 3 && h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF
        || h.Length >= 8 && h[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
        || h.Length >= 12 && h[..4].SequenceEqual("RIFF"u8) && h[8..12].SequenceEqual("WEBP"u8)
        || h.Length >= 6 && (h[..6].SequenceEqual("GIF89a"u8) || h[..6].SequenceEqual("GIF87a"u8));

    private static (SKBitmap Bitmap, SKEncodedOrigin Origin) DecodeBitmap(byte[] bytes)
    {
        using var data = SKData.CreateCopy(bytes);
        using var codec = SKCodec.Create(data) ?? throw new UnsupportedPhotoException(UnreadableMessage);
        if (codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp or SKEncodedImageFormat.Gif))
            throw new UnsupportedPhotoException(UnreadableMessage);
        var (width, height) = (codec.Info.Width, codec.Info.Height);
        if (width <= 0 || height <= 0) throw new UnsupportedPhotoException(UnreadableMessage);
        if ((long)width * height > MaxPixels)
            throw new UnsupportedPhotoException("This photo is too large to process. The original is kept. Try a smaller copy.");

        // No colour space on the target, so pixels come out as stored, with no ICC conversion.
        var info = Photo.Info(width, height);
        var bitmap = new SKBitmap(info);
        // Frame 0 only, for animated GIFs and WebPs. A truncated file decodes as far as it goes, as before.
        var result = codec.GetPixels(info, bitmap.GetPixels(), new SKCodecOptions(0));
        if (result is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            bitmap.Dispose();
            throw new UnsupportedPhotoException(UnreadableMessage);
        }
        bitmap.NotifyPixelsChanged();
        return (bitmap, codec.EncodedOrigin);
    }

    // Returns the source itself when nothing needs to change. Quarter turns and mirrors map pixels exactly.
    internal static SKBitmap Orient(SKBitmap source, SKEncodedOrigin origin)
    {
        float w = source.Width, h = source.Height;
        SKMatrix matrix;
        switch (origin)
        {
            case SKEncodedOrigin.TopRight: matrix = new SKMatrix(-1, 0, w, 0, 1, 0, 0, 0, 1); break;
            case SKEncodedOrigin.BottomRight: matrix = new SKMatrix(-1, 0, w, 0, -1, h, 0, 0, 1); break;
            case SKEncodedOrigin.BottomLeft: matrix = new SKMatrix(1, 0, 0, 0, -1, h, 0, 0, 1); break;
            case SKEncodedOrigin.LeftTop: matrix = new SKMatrix(0, 1, 0, 1, 0, 0, 0, 0, 1); break;
            case SKEncodedOrigin.RightTop: matrix = new SKMatrix(0, -1, h, 1, 0, 0, 0, 0, 1); break;
            case SKEncodedOrigin.RightBottom: matrix = new SKMatrix(0, -1, h, -1, 0, w, 0, 0, 1); break;
            case SKEncodedOrigin.LeftBottom: matrix = new SKMatrix(0, 1, 0, -1, 0, w, 0, 0, 1); break;
            default: return source;
        }
        var turned = origin >= SKEncodedOrigin.LeftTop;
        var result = new SKBitmap(Photo.Info(turned ? source.Height : source.Width, turned ? source.Width : source.Height));
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.Transparent);
        canvas.SetMatrix(matrix);
        canvas.DrawBitmap(source, 0, 0, Photo.Exact);
        return result;
    }

    public static byte[] Thumbnail(Photo source)
    {
        // Fit inside 480 × 600 (enlarging small photos), centred on the plate colour.
        const int width = 480, height = 600;
        var scale = Math.Min(width / (double)source.Width, height / (double)source.Height);
        using var fitted = source.Resize(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
        using var thumb = new Photo(width, height, Plate);
        thumb.Draw(fitted, (width - fitted.Width) / 2, (height - fitted.Height) / 2);
        return thumb.Encode(PhotoFormat.Jpeg, 82);
    }

    // The portrait on the left, the chosen pieces in a grid on the right. No text, so nothing to translate or misread.
    public static Photo LookBoard(byte[] portrait, IReadOnlyList<byte[]> pieces)
    {
        const int width = 1600, height = 1000, gutter = 32;
        var board = new Photo(width, height, Paper);
        try
        {
            using (var person = Load(portrait))
            {
                Place(board, person, SKRectI.Create(gutter, gutter, 620, height - 2 * gutter));
            }

            var count = Math.Min(pieces.Count, 6);
            var cols = count <= 1 ? 1 : count <= 4 ? 2 : 3;
            var rows = (int)Math.Ceiling(count / (double)cols);
            var left = 620 + 2 * gutter;
            var cellW = (width - left - gutter - (cols - 1) * gutter) / cols;
            var cellH = (height - 2 * gutter - (rows - 1) * gutter) / rows;
            for (var i = 0; i < count; i++)
            {
                using var piece = Load(pieces[i]);
                var x = left + i % cols * (cellW + gutter);
                var y = gutter + i / cols * (cellH + gutter);
                Place(board, piece, SKRectI.Create(x, y, cellW, cellH));
            }
            return board;
        }
        catch
        {
            board.Dispose();
            throw;
        }
    }

    private static void Place(Photo board, Photo source, SKRectI area)
    {
        using var fitted = source.ResizeToFit(area.Width, area.Height);
        board.Draw(fitted, area.Left + (area.Width - fitted.Width) / 2, area.Top + (area.Height - fitted.Height) / 2);
    }

    public static byte[] ToPng(byte[] bytes)
    {
        using var image = Load(bytes);
        if (Math.Max(image.Width, image.Height) <= 1536) return image.Encode(PhotoFormat.Png);
        using var smaller = image.ResizeToFit(1536, 1536);
        return smaller.Encode(PhotoFormat.Png);
    }

    public static Task SaveJpegAsync(Photo image, Stream output, CancellationToken ct) =>
        output.WriteAsync(image.Encode(PhotoFormat.Jpeg, 90), ct).AsTask();

    // Estimate the background from the border, then treat pixels that differ from it as garment.
    private static (Rgba Background, bool[,] Mask, SKRectI Bounds) Segment(Photo image)
    {
        int w = image.Width, h = image.Height;
        var pixels = image.Pixels;
        var step = Math.Max(1, Math.Min(w, h) / 200);
        var border = new List<Rgba>();
        for (var y = 0; y < h; y += step)
        {
            var row = pixels.Slice(y * w, w);
            var edgeRow = y < h * 0.04 || y > h * 0.96;
            for (var x = 0; x < w; x += step)
            {
                if (edgeRow || x < w * 0.04 || x > w * 0.96) border.Add(row[x]);
            }
        }
        var bg = Median(border);
        var threshold = Math.Max(28, Spread(border, bg) * 2.2);

        var mask = new bool[w, h];
        int minX = w, minY = h, maxX = 0, maxY = 0, count = 0;
        for (var y = 0; y < h; y++)
        {
            var row = pixels.Slice(y * w, w);
            for (var x = 0; x < w; x++)
            {
                if (Distance(row[x], bg) > threshold)
                {
                    mask[x, y] = true;
                    count++;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                }
            }
        }

        // If almost nothing (or almost everything) separates from the background, fall back to the whole frame.
        var coverage = count / (double)(w * h);
        if (coverage < 0.02 || coverage > 0.92 || maxX <= minX || maxY <= minY)
            return (bg, mask, SKRectI.Create(0, 0, w, h));
        return (bg, mask, new SKRectI(minX, minY, maxX + 1, maxY + 1));
    }

    public static (Photo Image, string Notes) Catalogue(Photo source, EditOptions options)
    {
        var notes = new List<string>();
        using var working = source.Rotate(options.Rotate);
        if (options.Rotate != 0) notes.Add($"Rotated {(options.Rotate > 0 ? "right" : "left")}.");

        var (bg, mask, bounds) = Segment(working);
        var separated = bounds.Width < working.Width || bounds.Height < working.Height;
        var replace = options.ReplaceBackground && separated;

        // White balance from the background: a neutral surface should read as neutral.
        var avg = (bg.R + bg.G + bg.B) / 3.0;
        var (gainR, gainG, gainB) = (Clamp(avg / Math.Max(1, (double)bg.R)), Clamp(avg / Math.Max(1, (double)bg.G)), Clamp(avg / Math.Max(1, (double)bg.B)));
        if (options.Warmth != 0) { gainR *= 1 + options.Warmth; gainB *= 1 - options.Warmth; }

        using var cutout = new Photo(bounds.Width, bounds.Height, default);
        var src = working.Pixels;
        var dst = cutout.Pixels;
        for (var y = 0; y < bounds.Height; y++)
        {
            var s = src.Slice((bounds.Top + y) * working.Width, working.Width);
            var d = dst.Slice(y * bounds.Width, bounds.Width);
            for (var x = 0; x < bounds.Width; x++)
            {
                var p = s[bounds.Left + x];
                var r = p.R * gainR; var g = p.G * gainG; var b = p.B * gainB;
                if (options.Brightness != 0) { r += 255 * options.Brightness; g += 255 * options.Brightness; b += 255 * options.Brightness; }
                var inside = mask[bounds.Left + x, bounds.Top + y];
                var alpha = replace ? (inside ? 255 : Feather(mask, bounds.Left + x, bounds.Top + y)) : 255;
                d[x] = Premultiply(ToByte(r), ToByte(g), ToByte(b), alpha);
            }
        }
        cutout.Changed();
        if (replace) notes.Add("Placed on a neutral background with a soft shadow.");
        else if (!separated) notes.Add("The garment couldn't be separated from a busy background, so the background was kept.");
        else notes.Add("Kept the original background.");
        notes.Add("Colour balanced against the background.");

        // Compose onto a 4:5 plate with matched margins and the whole piece in frame.
        const int outW = 1600, outH = 2000;
        var usableW = outW * (1 - 2 * options.Margin);
        var usableH = outH * (1 - 2 * options.Margin);
        var scale = Math.Min(usableW / cutout.Width, usableH / cutout.Height);
        using var sized = cutout.Resize(Math.Max(1, (int)(cutout.Width * scale)), Math.Max(1, (int)(cutout.Height * scale)));
        var (originX, originY) = ((outW - sized.Width) / 2, (outH - sized.Height) / 2);

        var canvas = new Photo(outW, outH, replace ? Plate : bg);
        if (replace)
        {
            // Natural shadow: a blurred, offset silhouette at low opacity.
            var shaped = options.Presentation == "shaped";
            using var shadow = new Photo(sized.Width, sized.Height, default);
            var opacity = shaped ? 0.32 : 0.22;
            var silhouette = sized.Pixels;
            var shade = shadow.Pixels;
            for (var i = 0; i < shade.Length; i++)
                shade[i] = Premultiply(ToByte(0.25 * 255), ToByte(0.2 * 255), ToByte(0.15 * 255), (int)Math.Round(silhouette[i].A * opacity));
            shadow.Changed();
            var (dx, dy) = shaped ? (0, 24) : (6, 14);
            using var drawing = new SKCanvas(canvas.Bitmap);
            using var blur = SKImageFilter.CreateBlur(shaped ? 28 : 16, shaped ? 28 : 16);
            using var paint = new SKPaint { ImageFilter = blur };
            drawing.DrawBitmap(shadow.Bitmap, originX + dx, originY + dy, Photo.Exact, paint);
        }
        canvas.Draw(sized, originX, originY);

        notes.Add(options.Margin > 0.12 ? "Looser crop." : options.Margin < 0.08 ? "Tighter crop." : "Centred with even margins.");
        if (options.Presentation == "shaped") notes.Add("Deeper shadow for a gently shaped look.");
        if (options.Unsupported is { Count: > 0 })
            notes.Add($"Not available without an image model: {string.Join(", ", options.Unsupported)}.");
        return (canvas, string.Join(' ', notes));
    }

    public static PhotoAnalysis Analyze(Photo image)
    {
        var (_, mask, bounds) = Segment(image);
        var pixels = image.Pixels;
        var w = image.Width;
        var step = Math.Max(1, Math.Min(bounds.Width, bounds.Height) / 120);
        var samples = new List<Rgba>();
        double gx = 0, gy = 0;
        for (var y = bounds.Top + step; y < bounds.Bottom - step; y += step)
        {
            var row = pixels.Slice(y * w, w);
            var up = pixels.Slice((y - step) * w, w);
            for (var x = bounds.Left + step; x < bounds.Right - step; x += step)
            {
                if (!mask[x, y] && bounds.Width < w) continue;
                samples.Add(row[x]);
                gx += Math.Abs(Luma(row[x]) - Luma(row[x - step]));
                gy += Math.Abs(Luma(row[x]) - Luma(up[x]));
            }
        }
        if (samples.Count < 50) return new PhotoAnalysis(null, 0, null, 0);

        var dominant = Median(samples);
        var (name, dist) = ColorNames.Nearest(dominant);
        var colorConfidence = Math.Clamp(1 - dist / 120.0, 0.2, 0.9);

        var lumaSpread = Spread(samples, dominant);
        var energy = (gx + gy) / samples.Count;
        string pattern; double patternConfidence;
        if (energy < 6 && lumaSpread < 22) { pattern = "solid"; patternConfidence = 0.7; }
        else if (gx > gy * 1.8 || gy > gx * 1.8) { pattern = "striped"; patternConfidence = 0.55; }
        else if (energy > 14) { pattern = "patterned"; patternConfidence = 0.45; }
        else { pattern = "textured"; patternConfidence = 0.4; }
        return new PhotoAnalysis(name, Math.Round(colorConfidence, 2), pattern, patternConfidence);
    }

    private static int Feather(bool[,] mask, int x, int y)
    {
        int w = mask.GetLength(0), h = mask.GetLength(1), hits = 0, total = 0;
        for (var dy = -2; dy <= 2; dy++)
            for (var dx = -2; dx <= 2; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                total++;
                if (mask[nx, ny]) hits++;
            }
        return total == 0 ? 0 : 255 * hits / total;
    }

    private static Rgba Premultiply(byte r, byte g, byte b, int a) => a >= 255
        ? new Rgba(r, g, b)
        : new Rgba((byte)((r * a + 127) / 255), (byte)((g * a + 127) / 255), (byte)((b * a + 127) / 255), (byte)a);

    private static double Luma(Rgba p) => 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;
    private static double Distance(Rgba a, Rgba b) => Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));
    private static double Clamp(double gain) => Math.Clamp(gain, 0.85, 1.18);
    private static byte ToByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

    private static Rgba Median(List<Rgba> pixels)
    {
        static byte M(IEnumerable<byte> v) { var s = v.Order().ToArray(); return s[s.Length / 2]; }
        return new Rgba(M(pixels.Select(p => p.R)), M(pixels.Select(p => p.G)), M(pixels.Select(p => p.B)));
    }

    private static double Spread(List<Rgba> pixels, Rgba center)
    {
        var d = pixels.Select(p => Distance(p, center)).Order().ToArray();
        return d[(int)(d.Length * 0.75)];
    }
}

internal static class TextExtensions
{
    public static bool ContainsAny(this string text, params string[] terms) => terms.Any(text.Contains);
}

public static class ColorNames
{
    private static readonly (string Name, Rgba Color)[] Palette =
    [
        ("white", new(245, 245, 242)), ("ivory", new(238, 232, 214)), ("cream", new(240, 228, 200)), ("light grey", new(200, 200, 198)),
        ("grey", new(140, 140, 140)), ("charcoal", new(64, 66, 70)), ("black", new(28, 28, 30)), ("navy", new(32, 44, 78)),
        ("blue", new(52, 92, 168)), ("light blue", new(150, 180, 215)), ("indigo", new(48, 58, 96)), ("teal", new(40, 110, 115)),
        ("green", new(60, 120, 70)), ("olive", new(110, 108, 60)), ("sage", new(150, 165, 135)), ("khaki", new(176, 160, 120)),
        ("beige", new(214, 196, 164)), ("tan", new(190, 150, 105)), ("camel", new(185, 140, 90)), ("brown", new(110, 72, 45)),
        ("chocolate", new(70, 45, 32)), ("burgundy", new(105, 30, 45)), ("red", new(185, 40, 45)), ("pink", new(225, 160, 175)),
        ("purple", new(100, 60, 120)), ("lavender", new(180, 165, 210)), ("yellow", new(225, 200, 70)), ("mustard", new(195, 155, 45)),
        ("orange", new(225, 120, 50)), ("rust", new(160, 75, 40)),
    ];

    public static (string Name, double Distance) Nearest(Rgba c)
    {
        var best = Palette.MinBy(p => Weighted(c, p.Color));
        return (best.Name, Math.Sqrt(Weighted(c, best.Color)));
    }

    // Redmean distance: cheap and closer to perception than plain RGB.
    private static double Weighted(Rgba a, Rgba b)
    {
        var rm = (a.R + b.R) / 2.0;
        double dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
        return (2 + rm / 256) * dr * dr + 4 * dg * dg + (2 + (255 - rm) / 256) * db * db;
    }
}
