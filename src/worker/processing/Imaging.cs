using System.Runtime.InteropServices;
using SkiaSharp;

namespace Cloakroom.Worker;

public sealed record PhotoAnalysis(string? ColorName, double ColorConfidence, string? Pattern, double PatternConfidence);

// Background is the border's median color, PlateDistance how far that is from the catalog plate. Coverage is the item's share of the frame.
// ItemLuma is the item's median brightness (0-255), or null when it doesn't separate from the background.
// Alpha is set for a cutout (a transparent background): how clean its edge is. Background distance and spread don't apply then.
public sealed record PhotoInspection(Rgba Background, double PlateDistance, double BorderSpread, double Coverage, bool Found, bool TouchesEdge,
    AlphaQuality? Alpha = null);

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

// One pixel, in the byte order the photo stores it. Colors are premultiplied by alpha, which matters for cutouts:
// finished catalog photos have a transparent background.
[StructLayout(LayoutKind.Sequential)]
public readonly record struct Rgba(byte R, byte G, byte B, byte A = 255);

public enum PhotoFormat { Jpeg, Png, Webp }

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

    internal static Photo Empty(int width, int height) => new(width, height, default);

    // JPEG has no alpha, so a cutout is flattened onto white first rather than onto black.
    public byte[] Encode(PhotoFormat format, int quality = 90)
    {
        if (format == PhotoFormat.Jpeg && HasTransparency())
        {
            using var flat = Flatten(new Rgba(255, 255, 255));
            return flat.Encode(format, quality);
        }
        using var data = format switch
        {
            PhotoFormat.Jpeg => _bitmap.PeekPixels().Encode(new SKJpegEncoderOptions(quality, SKJpegEncoderDownsample.Downsample420, SKJpegEncoderAlphaOption.Ignore)),
            PhotoFormat.Webp => _bitmap.PeekPixels().Encode(new SKWebpEncoderOptions(SKWebpEncoderCompression.Lossy, quality)),
            _ => _bitmap.PeekPixels().Encode(SKPngEncoderOptions.Default),
        };
        return data?.ToArray() ?? throw new InvalidOperationException($"The photo couldn't be encoded as {format}.");
    }

    // The photo drawn over a solid color: for viewers and models that don't handle transparency.
    public Photo Flatten(Rgba background)
    {
        var flat = new Photo(Width, Height, background with { A = 255 });
        flat.Draw(this, 0, 0);
        return flat;
    }

    // Any pixel that isn't fully opaque, sampled on a coarse grid.
    public bool HasTransparency()
    {
        if (_bitmap.AlphaType == SKAlphaType.Opaque) return false;
        var pixels = Pixels;
        var step = Math.Max(1, (int)Math.Sqrt(pixels.Length / 40000.0));
        for (var y = 0; y < Height; y += step)
            for (var x = 0; x < Width; x += step)
                if (pixels[y * Width + x].A < 250) return true;
        return false;
    }

    internal void Changed() => _bitmap.NotifyPixelsChanged();

    internal static SKImageInfo Info(int width, int height) => new(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);

    public void Dispose() => _bitmap.Dispose();
}

public static partial class Imaging
{
    private static readonly Rgba Plate = new(0xF5, 0xF3, 0xEF);
    private static readonly Rgba Paper = new(0xFA, 0xF9, 0xF4);

    // About 7000 × 7000. A phone photo is 12 to 48 MP; anything bigger is a decompression bomb, not a garment.
    public const long MaxPixels = 50_000_000;

    private const string UnreadableMessage = "This photo format can't be processed here. The original is kept. Try a JPEG or PNG for a catalog edit.";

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

        // No color space on the target, so pixels come out as stored, with no ICC conversion.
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

    public const string WebpType = "image/webp";

    // Fit inside 480 × 600 (enlarging small photos), centered. A photo is a JPEG on the plate color; a cutout stays transparent.
    public static byte[] Thumbnail(Photo source) => ThumbnailWithType(source).Bytes;

    public static (byte[] Bytes, string ContentType) ThumbnailWithType(Photo source)
    {
        const int width = 480, height = 600;
        var cutout = source.HasTransparency();
        var scale = Math.Min(width / (double)source.Width, height / (double)source.Height);
        using var fitted = source.Resize(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
        using var thumb = new Photo(width, height, cutout ? default : Plate);
        thumb.Draw(fitted, (width - fitted.Width) / 2, (height - fitted.Height) / 2);
        return cutout ? (thumb.Encode(PhotoFormat.Webp, 88), WebpType) : (thumb.Encode(PhotoFormat.Jpeg, 82), "image/jpeg");
    }

    // A cutout's small JPEG on white, for viewers that show transparency badly.
    public static byte[] FlatThumbnail(Photo source)
    {
        const int width = 480, height = 600;
        var scale = Math.Min(width / (double)source.Width, height / (double)source.Height);
        using var fitted = source.Resize(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)));
        using var thumb = new Photo(width, height, new Rgba(255, 255, 255));
        thumb.Draw(fitted, (width - fitted.Width) / 2, (height - fitted.Height) / 2);
        return thumb.Encode(PhotoFormat.Jpeg, 85);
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

            // Callers cap a try-on at TryOnLimits.MaxPieces; four rows of four is as many as the grid lays out legibly.
            var count = Math.Min(pieces.Count, 16);
            var cols = count <= 1 ? 1 : count <= 4 ? 2 : count <= 9 ? 3 : 4;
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

    public const int SheetWidth = 1024, SheetHeight = 1536;

    // Every garment of a try-on on one white sheet, in reading order (left to right, top to bottom), so an image model
    // that takes few inputs still sees them all. Cutouts land on white.
    public static Photo GarmentSheet(IReadOnlyList<byte[]> pieces)
    {
        const int padding = 10;
        var sheet = new Photo(SheetWidth, SheetHeight, new Rgba(255, 255, 255));
        try
        {
            var (cols, rows) = SheetGrid(pieces.Count);
            if (cols == 0) return sheet;
            var cellW = SheetWidth / cols;
            var cellH = SheetHeight / rows;
            for (var i = 0; i < pieces.Count; i++)
            {
                using var piece = Load(pieces[i]);
                var boxW = cellW - 2 * padding;
                var boxH = cellH - 2 * padding;
                var scale = Math.Min(boxW / (double)piece.Width, boxH / (double)piece.Height);
                using var fitted = piece.Resize(Math.Clamp((int)Math.Round(piece.Width * scale), 1, boxW), Math.Clamp((int)Math.Round(piece.Height * scale), 1, boxH));
                var x = i % cols * cellW + (cellW - fitted.Width) / 2;
                var y = i / cols * cellH + (cellH - fitted.Height) / 2;
                sheet.Draw(fitted, x, y);
            }
            return sheet;
        }
        catch
        {
            sheet.Dispose();
            throw;
        }
    }

    // Columns and rows for a garment sheet: one piece fills it, up to four sit two across, and more sit three across.
    public static (int Cols, int Rows) SheetGrid(int count)
    {
        if (count <= 0) return (0, 0);
        var cols = count == 1 ? 1 : count <= 4 ? 2 : 3;
        return (cols, (count + cols - 1) / cols);
    }

    private static void Place(Photo board, Photo source, SKRectI area)
    {
        using var fitted = source.ResizeToFit(area.Width, area.Height);
        board.Draw(fitted, area.Left + (area.Width - fitted.Width) / 2, area.Top + (area.Height - fitted.Height) / 2);
    }

    // flatten: draw a cutout over this color first, for models that expect an opaque photo.
    public static byte[] ToPng(byte[] bytes, Rgba? flatten = null)
    {
        using var image = Load(bytes);
        using var smaller = Math.Max(image.Width, image.Height) <= 1536 ? image.Clone() : image.ResizeToFit(1536, 1536);
        if (flatten is not { } color || !smaller.HasTransparency()) return smaller.Encode(PhotoFormat.Png);
        using var flat = smaller.Flatten(color);
        return flat.Encode(PhotoFormat.Png);
    }

    public static Task SaveJpegAsync(Photo image, Stream output, CancellationToken ct) =>
        output.WriteAsync(image.Encode(PhotoFormat.Jpeg, 90), ct).AsTask();

    // A cutout: most of its border is transparent.
    internal static bool IsCutout(Photo image)
    {
        var border = BorderSample(image);
        return border.Count > 0 && border.Count(p => p.A < 16) >= border.Count * 0.6;
    }

    // Estimate the background from the border, then treat pixels that differ from it as garment.
    // In a cutout the garment is whatever is mostly opaque, and the background comes back fully transparent.
    internal static (Rgba Background, bool[,] Mask, SKRectI Bounds) Segment(Photo image, int floor = 28)
    {
        int w = image.Width, h = image.Height;
        var pixels = image.Pixels;
        if (IsCutout(image)) return SegmentAlpha(image);
        var border = BorderSample(image);
        var bg = Median(border);
        var threshold = Math.Max(floor, Spread(border, bg) * 2.2);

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

    private static (Rgba Background, bool[,] Mask, SKRectI Bounds) SegmentAlpha(Photo image)
    {
        int w = image.Width, h = image.Height;
        var pixels = image.Pixels;
        var mask = new bool[w, h];
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                if (pixels[y * w + x].A < 128) continue;
                mask[x, y] = true;
                if (x < minX) minX = x; if (x > maxX) maxX = x;
                if (y < minY) minY = y; if (y > maxY) maxY = y;
            }
        if (maxX < minX) return (default, mask, SKRectI.Create(0, 0, w, h));
        return (default, mask, new SKRectI(minX, minY, maxX + 1, maxY + 1));
    }

    // Whether the garment separates from its background. Without that, replacing the background does nothing,
    // and the result mustn't be offered as a catalog photo.
    public static bool Separates(Photo image)
    {
        var (_, _, bounds) = Segment(image);
        return bounds.Width < image.Width || bounds.Height < image.Height;
    }

    // A generated backdrop is clean, so a pale item that doesn't stand out at the usual threshold gets a finer one.
    internal static (Rgba Background, bool[,] Mask, SKRectI Bounds) SegmentGenerated(Photo image)
    {
        var first = Segment(image);
        if (first.Bounds.Width < image.Width || first.Bounds.Height < image.Height) return first;
        return Segment(image, 12);
    }

    // Measures a generated catalog photo: how far its border is from the house background and how even it is,
    // and where the item sits.
    public static PhotoInspection Inspect(Photo image)
    {
        var segment = SegmentGenerated(image);
        var (bg, mask, bounds) = segment;
        int w = image.Width, h = image.Height;
        var found = bounds.Width < w || bounds.Height < h;
        var border = BorderSample(image);
        var count = 0;
        if (found)
        {
            for (var y = bounds.Top; y < bounds.Bottom; y++)
                for (var x = bounds.Left; x < bounds.Right; x++)
                    if (mask[x, y]) count++;
        }
        var edge = Math.Max(2, Math.Min(w, h) / 100);
        var touches = found && (bounds.Left <= edge || bounds.Top <= edge || bounds.Right >= w - edge || bounds.Bottom >= h - edge);
        if (IsCutout(image))
            return new PhotoInspection(bg, 0, 0, found ? count / (double)(w * h) : 0, found, touches, Quality(image));
        return new PhotoInspection(bg, Distance(bg, Plate), Spread(border, bg), found ? count / (double)(w * h) : 0, found, touches);
    }

    // Places a generated photo on a transparent 4:5 canvas: the item cut out (when the model didn't already), cropped to it,
    // and centered with the same margins as every other catalog photo. No backdrop and no shadow, so it sits on any surface.
    public static (Photo Image, string Notes) Stage(Photo generated, EditOptions options, bool accessory)
    {
        var notes = new List<string>();
        using var cut = IsCutout(generated) ? Clean(generated) : Matte(generated);
        var (_, _, bounds) = SegmentAlpha(cut);
        var found = bounds.Width < cut.Width || bounds.Height < cut.Height;
        var item = found ? bounds : SKRectI.Create(0, 0, cut.Width, cut.Height);

        using var cropped = cut.Crop(item.Left, item.Top, item.Width, item.Height);
        Adjust(cropped, options);

        const int outW = 1600, outH = 2000;
        var margin = accessory ? Math.Max(options.Margin, 0.16) : options.Margin;
        var scale = Math.Min(outW * (1 - 2 * margin) / item.Width, outH * (1 - 2 * margin) / item.Height);
        using var sized = cropped.Resize(Math.Max(1, (int)(cropped.Width * scale)), Math.Max(1, (int)(cropped.Height * scale)));
        var canvas = Photo.Empty(outW, outH);
        canvas.Draw(sized, (outW - sized.Width) / 2, (outH - sized.Height) / 2);

        notes.Add(options.Margin > 0.12 ? "Looser crop." : options.Margin < 0.08 ? "Tighter crop." : "Centered with even margins.");
        if (options.Brightness > 0) notes.Add("Brighter.");
        if (options.Brightness < 0) notes.Add("Darker.");
        if (options.Warmth > 0) notes.Add("Warmer.");
        if (options.Warmth < 0) notes.Add("Cooler.");
        return (canvas, string.Join(' ', notes));
    }

    // Brightness and warmth requests, on premultiplied pixels.
    private static void Adjust(Photo photo, EditOptions options)
    {
        if (options.Brightness == 0 && options.Warmth == 0) return;
        var pixels = photo.Pixels;
        double warmR = 1 + options.Warmth, warmB = 1 - options.Warmth;
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            if (p.A == 0) continue;
            var lift = 255 * options.Brightness * p.A / 255.0;
            pixels[i] = new Rgba(ToByte(Math.Min(p.A, p.R * warmR + lift)), ToByte(Math.Min(p.A, p.G + lift)), ToByte(Math.Min(p.A, p.B * warmB + lift)), p.A);
        }
        photo.Changed();
    }

    // Strong enough to even out a backdrop's falloff, too weak to recolor the item.
    private static double Gain(byte target, double measured) => Math.Clamp(target / Math.Max(1.0, measured), 0.85, 1.18);

    // The backdrop's color across the frame, from a coarse grid of the pixels that aren't the item. Cells the item
    // covers take the average of their neighbors, so the field runs smoothly underneath it.
    private sealed class BackgroundField
    {
        private const int Cell = 48;
        private readonly int _cols, _rows;
        private readonly double[,,] _c;

        public BackgroundField(Photo image, bool[,] mask)
        {
            int w = image.Width, h = image.Height;
            _cols = Math.Max(1, (w + Cell - 1) / Cell);
            _rows = Math.Max(1, (h + Cell - 1) / Cell);
            _c = new double[_cols, _rows, 3];
            var known = new bool[_cols, _rows];
            var pixels = image.Pixels;
            var r = new List<byte>(); var g = new List<byte>(); var b = new List<byte>();
            for (var cy = 0; cy < _rows; cy++)
                for (var cx = 0; cx < _cols; cx++)
                {
                    r.Clear(); g.Clear(); b.Clear();
                    var total = 0;
                    for (var y = cy * Cell; y < Math.Min(h, (cy + 1) * Cell); y += 3)
                        for (var x = cx * Cell; x < Math.Min(w, (cx + 1) * Cell); x += 3)
                        {
                            total++;
                            if (mask[x, y]) continue;
                            var p = pixels[y * w + x];
                            r.Add(p.R); g.Add(p.G); b.Add(p.B);
                        }
                    // Mostly item: leave it to the neighbors.
                    if (r.Count < total / 3 || r.Count == 0) continue;
                    // The lit backdrop, not the soft shadow under the item, sets the level.
                    _c[cx, cy, 0] = Upper(r); _c[cx, cy, 1] = Upper(g); _c[cx, cy, 2] = Upper(b);
                    known[cx, cy] = true;
                }
            Fill(known);
        }

        private static double Upper(List<byte> values)
        {
            values.Sort();
            return values[(int)(values.Count * 0.7)];
        }

        private void Fill(bool[,] known)
        {
            if (!known.Cast<bool>().Any())
            {
                for (var cy = 0; cy < _rows; cy++) for (var cx = 0; cx < _cols; cx++) { _c[cx, cy, 0] = Plate.R; _c[cx, cy, 1] = Plate.G; _c[cx, cy, 2] = Plate.B; }
                return;
            }
            while (known.Cast<bool>().Any(v => !v))
            {
                var next = (bool[,])known.Clone();
                for (var cy = 0; cy < _rows; cy++)
                    for (var cx = 0; cx < _cols; cx++)
                    {
                        if (known[cx, cy]) continue;
                        double sr = 0, sg = 0, sb = 0; var n = 0;
                        for (var ny = Math.Max(0, cy - 1); ny <= Math.Min(_rows - 1, cy + 1); ny++)
                            for (var nx = Math.Max(0, cx - 1); nx <= Math.Min(_cols - 1, cx + 1); nx++)
                                if (known[nx, ny]) { sr += _c[nx, ny, 0]; sg += _c[nx, ny, 1]; sb += _c[nx, ny, 2]; n++; }
                        if (n == 0) continue;
                        _c[cx, cy, 0] = sr / n; _c[cx, cy, 1] = sg / n; _c[cx, cy, 2] = sb / n;
                        next[cx, cy] = true;
                    }
                Array.Copy(next, known, next.Length);
            }
        }

        public (double R, double G, double B) At(int x, int y)
        {
            var fx = Math.Clamp((x + 0.5) / Cell - 0.5, 0, _cols - 1);
            var fy = Math.Clamp((y + 0.5) / Cell - 0.5, 0, _rows - 1);
            int x0 = (int)fx, y0 = (int)fy, x1 = Math.Min(_cols - 1, x0 + 1), y1 = Math.Min(_rows - 1, y0 + 1);
            double tx = fx - x0, ty = fy - y0;
            double Lerp(int k) =>
                (_c[x0, y0, k] * (1 - tx) + _c[x1, y0, k] * tx) * (1 - ty) + (_c[x0, y1, k] * (1 - tx) + _c[x1, y1, k] * tx) * ty;
            return (Lerp(0), Lerp(1), Lerp(2));
        }
    }

    internal static List<Rgba> BorderSample(Photo image)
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
                if (edgeRow || x < w * 0.04 || x > w * 0.96) border.Add(row[x]);
        }
        return border;
    }

    // The photo's own garment cut out onto a transparent 4:5 canvas, white-balanced against its plain background.
    // A garment that doesn't separate from its background is refused: a photo with its background kept, framed in a matte,
    // is never a catalog photo.
    public static (Photo Image, string Notes) Catalog(Photo source, EditOptions options)
    {
        var notes = new List<string>();
        using var working = source.Rotate(options.Rotate);
        if (options.Rotate != 0) notes.Add($"Rotated {(options.Rotate > 0 ? "right" : "left")}.");

        Photo cut;
        if (IsCutout(working)) cut = Clean(working);
        else
        {
            var (bg, mask, bounds) = Segment(working);
            if (bounds.Width >= working.Width && bounds.Height >= working.Height)
                throw new UnsupportedPhotoException("Couldn't make a catalog photo: the piece doesn't stand out from its background. Keep the original, or retake it on a plain surface.");
            // White balance from the background: a neutral surface should read as neutral.
            var avg = (bg.R + bg.G + bg.B) / 3.0;
            var gains = (R: Clamp(avg / Math.Max(1, (double)bg.R)), G: Clamp(avg / Math.Max(1, (double)bg.G)), B: Clamp(avg / Math.Max(1, (double)bg.B)));
            cut = Cutout(working, bg, mask, gains);
            notes.Add("Color balanced against the background.");
        }
        using (cut)
        {
            var (_, _, item) = SegmentAlpha(cut);
            using var cropped = cut.Crop(item.Left, item.Top, item.Width, item.Height);
            Adjust(cropped, options);
            const int outW = 1600, outH = 2000;
            var scale = Math.Min(outW * (1 - 2 * options.Margin) / cropped.Width, outH * (1 - 2 * options.Margin) / cropped.Height);
            using var sized = cropped.Resize(Math.Max(1, (int)(cropped.Width * scale)), Math.Max(1, (int)(cropped.Height * scale)));
            var canvas = Photo.Empty(outW, outH);
            canvas.Draw(sized, (outW - sized.Width) / 2, (outH - sized.Height) / 2);
            notes.Insert(options.Rotate != 0 ? 1 : 0, "Background removed.");
            notes.Add(options.Margin > 0.12 ? "Looser crop." : options.Margin < 0.08 ? "Tighter crop." : "Centered with even margins.");
            if (options.Unsupported is { Count: > 0 })
                notes.Add($"Not available without an image model: {string.Join(", ", options.Unsupported)}.");
            return (canvas, string.Join(' ', notes));
        }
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
    internal static double Distance(Rgba a, Rgba b) => Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));
    private static double Clamp(double gain) => Math.Clamp(gain, 0.85, 1.18);
    private static byte ToByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

    internal static Rgba Median(List<Rgba> pixels)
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
        ("white", new(245, 245, 242)), ("ivory", new(238, 232, 214)), ("cream", new(240, 228, 200)), ("light gray", new(200, 200, 198)),
        ("gray", new(140, 140, 140)), ("charcoal", new(64, 66, 70)), ("black", new(28, 28, 30)), ("navy", new(32, 44, 78)),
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

// A garment's color in CIE Lab: the mean and spread of its main fabric, with drawcords, logos and shadows trimmed away.
// Confident is false when the main color was hard to pick out or the light couldn't be judged, so corrections stay gentle.
// Others: a phone photo's other main colors (floor, a neighbor), one of which may turn out to be the garment.
public sealed record GarmentColor(double L, double A, double B, double SpreadL, double SpreadA, double SpreadB, bool Confident, string Balance,
    IReadOnlyList<GarmentColor>? Others = null);

// Image models drift on color (navy to black, heathered green to charcoal, taupe to chocolate). This measures the garment
// in a trusted reference, moves the generated garment's color to match within limits, and reports what's left over.
public static class ColorFidelity
{
    // Pixels further than this from the fabric's main color (drawcords, logos, deep shadow, floor) don't count toward it.
    private const double ClusterRadius = 16;
    private const int MinPixels = 300;
    private static readonly double[] Linear = Enumerable.Range(0, 256).Select(i => { var c = i / 255.0; return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4); }).ToArray();

    // clean: the item sits on a plain background (a shop packshot, a drawing, a generated photo), so it can be cut out.
    // Otherwise it's a phone photo: the item fills the middle of the frame and the floor or neighbors are at the edges.
    // whiteBalance: take out the light's color cast first, judged from neutrals in the frame.
    public static GarmentColor? Measure(Photo image, bool clean, bool whiteBalance)
    {
        var (gains, balance) = whiteBalance ? WhiteBalance(image) : ((1.0, 1.0, 1.0), "none");
        var samples = clean ? MaskedSample(image, Imaging.Segment(image)) : CenterSample(image);
        if (samples is null) return null;
        var lab = samples.Select(p => ToLab(p, gains)).ToList();
        if (clean)
        {
            if (Dominant(lab) is not { } d) return null;
            return new GarmentColor(d.L, d.A, d.B, d.SL, d.SA, d.SB, d.Share >= 0.45, balance);
        }
        // The middle of a phone photo can hold floor between the legs or a neighbor's edge as well as the garment, so the main
        // colors are all kept; the generated garment later shows which of them is the item.
        var clusters = new List<Stats>();
        var rest = lab;
        while (clusters.Count < 3 && Dominant(rest) is { } c)
        {
            var share = c.Share * rest.Count / lab.Count;
            if (share < 0.15) break;
            clusters.Add(c with { Share = share });
            rest = rest.Where(p => Distance(p, c) >= ClusterRadius).ToList();
        }
        if (clusters.Count == 0) return null;
        // The floor and the rug fill more of the photo's edges than its middle; the item is the other way around. A main color
        // like that is background, unless nothing else is left; then the color counts as unclear.
        var edges = Imaging.BorderSample(image).Select(p => ToLab(p, gains)).ToList();
        double EdgeShare(Stats c) => edges.Count(p => Distance(p, c) < ClusterRadius) / (double)Math.Max(1, edges.Count);
        var items = clusters.Where(c => EdgeShare(c) <= c.Share).ToList();
        var unclear = items.Count == 0;
        if (unclear) items = clusters;
        GarmentColor From(Stats s) => new(s.L, s.A, s.B, s.SL, s.SA, s.SB, !unclear && s.Share >= 0.3 && balance != "gray-world", balance);
        return From(items[0]) with { Others = items.Skip(1).Select(From).ToList() };
    }

    private static double Distance((double L, double A, double B) p, Stats s) =>
        Math.Sqrt(Math.Pow(p.L - s.L, 2) + Math.Pow(p.A - s.A, 2) + Math.Pow(p.B - s.B, 2));

    // Which of a phone photo's main colors is the garment: the one the generated garment is closest to. The photo still sets the
    // exact color; the generated image only says where to look. When two are about as close, the color counts as unclear.
    private static GarmentColor Resolve(GarmentColor target, Stats g, double lightness)
    {
        if (target.Others is not { Count: > 0 } others) return target;
        var ranked = others.Prepend(target with { Others = null })
            .Select(c => (Color: c, Distance: Difference(g, c, lightness))).OrderBy(c => c.Distance).ToList();
        var (best, distance) = ranked[0];
        return ranked[1].Distance - distance < 8 ? best with { Confident = false } : best;
    }

    // Moves the generated garment toward the target: the mean shifts and the spread scales, both clamped so the fabric's own
    // texture and heathering survive, and only pixels that belong to the item change. lightness (0 to 1) is how far
    // brightness follows; a phone photo's exposure isn't trustworthy, a packshot's is. Returns the color difference before and after.
    public static (double Before, double After, bool Confident)? Match(Photo generated, GarmentColor target, double lightness)
    {
        var segment = Imaging.SegmentGenerated(generated);
        if (Generated(generated, segment) is not { } g) return null;
        target = Resolve(target, g, lightness);
        var before = Difference(g, target, lightness);
        var strength = target.Confident ? 1.0 : 0.5;
        var dL = Math.Clamp(target.L - g.L, -18, 18) * lightness * strength;
        var dA = Math.Clamp(target.A - g.A, -14, 14) * strength;
        var dB = Math.Clamp(target.B - g.B, -14, 14) * strength;
        var kL = 1 + (Ratio(target.SpreadL, g.SL) - 1) * lightness * strength;
        var kA = 1 + (Ratio(target.SpreadA, g.SA) - 1) * strength;
        var kB = 1 + (Ratio(target.SpreadB, g.SB) - 1) * strength;
        if (Math.Abs(dL) < 0.5 && Math.Abs(dA) < 0.5 && Math.Abs(dB) < 0.5 && Math.Abs(kL - 1) < 0.02 && Math.Abs(kA - 1) < 0.02 && Math.Abs(kB - 1) < 0.02)
            return (before, before, target.Confident);

        var bg = segment.Background;
        var cutout = Imaging.IsCutout(generated);
        var pixels = generated.Pixels;
        for (var i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            if (p.A == 0) continue;
            // Full correction on the item, fading to none on the backdrop and the soft shadow next to it. In a cutout the
            // backdrop is already gone, so every visible pixel is item; colors are unmixed from alpha first.
            var weight = cutout ? 1 : Math.Clamp((Imaging.Distance(p, bg) - 10) / 30, 0, 1);
            if (weight <= 0) continue;
            if (p.A < 255) p = Unpremultiply(p);
            var (l, a, b) = ToLab(p, (1, 1, 1));
            // The spread only stretches the fabric's own variation. Drawcords, prints and soft edges sit far from the fabric's
            // color, and stretching them too would push them past the backdrop into a halo.
            var l2 = l + dL + Math.Clamp(l - g.L, -ClusterRadius, ClusterRadius) * (kL - 1);
            var a2 = a + dA + Math.Clamp(a - g.A, -ClusterRadius, ClusterRadius) * (kA - 1);
            var b2 = b + dB + Math.Clamp(b - g.B, -ClusterRadius, ClusterRadius) * (kB - 1);
            var (r, gg, bb) = FromLab(l + (l2 - l) * weight, a + (a2 - a) * weight, b + (b2 - b) * weight);
            pixels[i] = p.A < 255 ? Premultiplied(r, gg, bb, p.A) : new Rgba(r, gg, bb, p.A);
        }
        generated.Changed();
        var after = Generated(generated, Imaging.SegmentGenerated(generated)) is { } g2 ? Difference(g2, target, lightness) : before;
        return (before, after, target.Confident);
    }

    // How far the generated garment's color is from the target, in ΔE with brightness weighted by lightness. Null when the
    // garment can't be found or its color in the photo is unclear.
    public static double? Difference(Photo generated, GarmentColor target, double lightness)
    {
        if (Generated(generated, Imaging.SegmentGenerated(generated)) is not { } g) return null;
        var resolved = Resolve(target, g, lightness);
        return resolved.Confident ? Difference(g, resolved, lightness) : null;
    }

    private static double Difference(Stats g, GarmentColor t, double lightness) =>
        Math.Sqrt(Math.Pow((t.L - g.L) * lightness, 2) + Math.Pow(t.A - g.A, 2) + Math.Pow(t.B - g.B, 2));

    private static double Ratio(double target, double generated) => Math.Clamp(target / Math.Max(0.5, generated), 0.85, 1.2);

    private sealed record Stats(double L, double A, double B, double SL, double SA, double SB, double Share);

    private static Stats? Generated(Photo image, (Rgba Background, bool[,] Mask, SKRectI Bounds) segment)
    {
        var samples = MaskedSample(image, segment);
        return samples is null ? null : Dominant(samples.Select(p => ToLab(p, (1, 1, 1))).ToList());
    }

    private static List<Rgba>? MaskedSample(Photo image, (Rgba Background, bool[,] Mask, SKRectI Bounds) segment)
    {
        var (_, mask, bounds) = segment;
        if (bounds.Width >= image.Width && bounds.Height >= image.Height) return null;
        var step = Step(bounds.Width * bounds.Height);
        var pixels = image.Pixels;
        var list = new List<Rgba>();
        for (var y = bounds.Top; y < bounds.Bottom; y += step)
            for (var x = bounds.Left; x < bounds.Right; x += step)
                // Partly transparent edge pixels are premultiplied, so they'd read darker than the fabric.
                if (mask[x, y] && pixels[y * image.Width + x].A >= 250) list.Add(pixels[y * image.Width + x]);
        return list.Count >= MinPixels ? list : null;
    }

    private static Rgba Unpremultiply(Rgba p) => p.A == 0 ? p : new Rgba(
        (byte)Math.Min(255, p.R * 255 / p.A), (byte)Math.Min(255, p.G * 255 / p.A), (byte)Math.Min(255, p.B * 255 / p.A), p.A);

    private static Rgba Premultiplied(byte r, byte g, byte b, byte a) =>
        new((byte)(r * a / 255), (byte)(g * a / 255), (byte)(b * a / 255), a);

    // The main fabric color of a cut-out or plainly backed item, for texture work.
    internal static (double L, double A, double B)? Fabric(Photo image, (Rgba Background, bool[,] Mask, SKRectI Bounds) segment) =>
        MaskedSample(image, segment) is { } s && Dominant(s.Select(p => ToLab(p, (1, 1, 1))).ToList()) is { } d ? (d.L, d.A, d.B) : null;

    // The main color in the middle of a phone photo.
    internal static (double L, double A, double B)? CenterFabric(Photo image) =>
        CenterSample(image) is { } s && Dominant(s.Select(p => ToLab(p, (1, 1, 1))).ToList()) is { } d ? (d.L, d.A, d.B) : null;

    internal static (double L, double A, double B) Lab(Rgba p) => ToLab(p, (1, 1, 1));
    internal static (byte R, byte G, byte B) Rgb(double l, double a, double b) => FromLab(l, a, b);

    // The middle of a phone photo, where the item is. Floor and neighboring clothes mostly sit outside it.
    private static List<Rgba>? CenterSample(Photo image)
    {
        int x0 = (int)(image.Width * 0.3), x1 = (int)(image.Width * 0.7), y0 = (int)(image.Height * 0.3), y1 = (int)(image.Height * 0.7);
        var step = Step((x1 - x0) * (y1 - y0));
        var pixels = image.Pixels;
        var list = new List<Rgba>();
        for (var y = y0; y < y1; y += step)
            for (var x = x0; x < x1; x += step)
                list.Add(pixels[y * image.Width + x]);
        return list.Count >= MinPixels ? list : null;
    }

    private static int Step(int area) => Math.Max(1, (int)Math.Sqrt(area / 40000.0));

    // The fabric's main color: start at the median, then keep re-centering on the pixels near it.
    private static Stats? Dominant(List<(double L, double A, double B)> lab)
    {
        if (lab.Count < MinPixels) return null;
        double Med(Func<(double L, double A, double B), double> f) { var v = lab.Select(f).Order().ToArray(); return v[v.Length / 2]; }
        var (mL, mA, mB) = (Med(p => p.L), Med(p => p.A), Med(p => p.B));
        List<(double L, double A, double B)> kept = lab;
        for (var round = 0; round < 3; round++)
        {
            var (cL, cA, cB) = (mL, mA, mB);
            kept = lab.Where(p => Math.Sqrt(Math.Pow(p.L - cL, 2) + Math.Pow(p.A - cA, 2) + Math.Pow(p.B - cB, 2)) < ClusterRadius).ToList();
            if (kept.Count < MinPixels / 2) return null;
            (mL, mA, mB) = (kept.Average(p => p.L), kept.Average(p => p.A), kept.Average(p => p.B));
        }
        double Sd(Func<(double L, double A, double B), double> f, double m) => Math.Sqrt(kept.Average(p => Math.Pow(f(p) - m, 2)));
        return new Stats(mL, mA, mB, Sd(p => p.L, mL), Sd(p => p.A, mA), Sd(p => p.B, mB), kept.Count / (double)lab.Count);
    }

    // Per-channel gains that take out what's left of the light's cast. Phones already balance most of it, so only a clearly
    // near-white object (a white print or tag, brighter and grayer than the floor) counts as a neutral. Cream drawcords, pale
    // wood and beige rugs don't: taken as neutral, they'd push the garment blue. Without one, a very weak gray-world guess from
    // the border is used, since a wood floor isn't gray. Gains are capped, so no scene can repaint the garment.
    public static ((double R, double G, double B) Gains, string Balance) WhiteBalance(Photo image)
    {
        var pixels = image.Pixels;
        var step = Step(image.Width * image.Height);
        var center = CenterSample(image);
        var fabric = center is null ? null : Dominant(center.Select(p => ToLab(p, (1, 1, 1))).ToList());
        var border = Imaging.Median(Imaging.BorderSample(image));
        var floor = ToLab(border, (1, 1, 1));
        var candidates = new List<(double Luma, Rgba P)>();
        for (var y = 0; y < image.Height; y += step)
            for (var x = 0; x < image.Width; x += step)
            {
                var p = pixels[y * image.Width + x];
                if (Math.Max(p.R, Math.Max(p.G, p.B)) >= 250) continue;
                var (l, a, b) = ToLab(p, (1, 1, 1));
                if (l < 60 || Math.Sqrt(a * a + b * b) > 12) continue;
                if (fabric is not null && Math.Sqrt(Math.Pow(l - fabric.L, 2) + Math.Pow(a - fabric.A, 2) + Math.Pow(b - fabric.B, 2)) < ClusterRadius) continue;
                candidates.Add((0.299 * p.R + 0.587 * p.G + 0.114 * p.B, p));
            }
        if (candidates.Count >= 20)
        {
            var bright = candidates.OrderByDescending(c => c.Luma).Take(Math.Max(20, candidates.Count / 5)).Select(c => c.P).ToList();
            var n = (R: bright.Select(p => Linear[p.R]).Order().ElementAt(bright.Count / 2),
                     G: bright.Select(p => Linear[p.G]).Order().ElementAt(bright.Count / 2),
                     B: bright.Select(p => Linear[p.B]).Order().ElementAt(bright.Count / 2));
            var (nl, na, nb) = FromLinear(n.R, n.G, n.B);
            var apart = Math.Sqrt(Math.Pow(nl - floor.L, 2) + Math.Pow(na - floor.A, 2) + Math.Pow(nb - floor.B, 2));
            if (nl >= 70 && Math.Sqrt(na * na + nb * nb) <= 8 && apart >= 12)
                return (Gains(n, 0.8, 0.85, 1.2), "neutral");
        }
        return (Gains((Linear[border.R], Linear[border.G], Linear[border.B]), 0.2, 0.95, 1.05), "gray-world");
    }

    private static (double, double, double) Gains((double R, double G, double B) n, double strength, double min, double max)
    {
        var mean = (n.R + n.G + n.B) / 3;
        double G(double c) => Math.Clamp(1 + (mean / Math.Max(1e-4, c) - 1) * strength, min, max);
        return (G(n.R), G(n.G), G(n.B));
    }

    private static (double L, double A, double B) ToLab(Rgba p, (double R, double G, double B) gains) =>
        FromLinear(Math.Min(1, Linear[p.R] * gains.R), Math.Min(1, Linear[p.G] * gains.G), Math.Min(1, Linear[p.B] * gains.B));

    private static (double L, double A, double B) FromLinear(double r, double g, double b)
    {
        var x = (0.4124 * r + 0.3576 * g + 0.1805 * b) / 0.95047;
        var y = 0.2126 * r + 0.7152 * g + 0.0722 * b;
        var z = (0.0193 * r + 0.1192 * g + 0.9505 * b) / 1.08883;
        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116;
        double fx = F(x), fy = F(y), fz = F(z);
        return (116 * fy - 16, 500 * (fx - fy), 200 * (fy - fz));
    }

    private static (byte R, byte G, byte B) FromLab(double l, double a, double b)
    {
        var fy = (l + 16) / 116;
        var fx = fy + a / 500;
        var fz = fy - b / 200;
        static double Inv(double t) => t * t * t > 0.008856 ? t * t * t : (t - 16.0 / 116) / 7.787;
        double x = Inv(fx) * 0.95047, y = Inv(fy), z = Inv(fz) * 1.08883;
        var r = 3.2406 * x - 1.5372 * y - 0.4986 * z;
        var g = -0.9689 * x + 1.8758 * y + 0.0415 * z;
        var bl = 0.0557 * x - 0.2040 * y + 1.0570 * z;
        static byte Encode(double c)
        {
            c = Math.Clamp(c, 0, 1);
            var s = c <= 0.0031308 ? 12.92 * c : 1.055 * Math.Pow(c, 1 / 2.4) - 0.055;
            return (byte)Math.Clamp(Math.Round(s * 255), 0, 255);
        }
        return (Encode(r), Encode(g), Encode(bl));
    }
}
