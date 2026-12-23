using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Cloakroom.Worker;

public sealed record PhotoAnalysis(string? ColorName, double ColorConfidence, string? Pattern, double PatternConfidence);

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

public static class Imaging
{
    private static readonly Rgba32 Plate = new(0xEE, 0xE7, 0xDA);

    // Only the photo formats we accept. Leaving out TIFF, BMP and the rest keeps their decoders unreachable
    // (ImageSharp 3.1 has known TIFF decoder advisories fixed only in licensed releases).
    private static readonly DecoderOptions Decoding = new()
    {
        Configuration = new Configuration(new JpegConfigurationModule(), new PngConfigurationModule(), new WebpConfigurationModule(), new GifConfigurationModule()),
        MaxFrames = 1,
    };

    public static Image<Rgba32> Decode(byte[] bytes) => Image.Load<Rgba32>(Decoding, bytes);

    public static Image<Rgba32> Load(byte[] bytes)
    {
        try
        {
            var image = Decode(bytes);
            image.Mutate(x => x.AutoOrient());
            // Work at a sensible size. Originals stay untouched in storage.
            if (Math.Max(image.Width, image.Height) > 2400)
                image.Mutate(x => x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(2400, 2400) }));
            return image;
        }
        catch (Exception ex) when (ex is ImageFormatException or NotSupportedException or UnknownImageFormatException)
        {
            throw new UnsupportedPhotoException("This photo format can't be processed here. The original is kept. Try a JPEG or PNG for a catalogue edit.");
        }
    }

    public static byte[] Thumbnail(Image<Rgba32> source)
    {
        using var thumb = source.Clone(x => x.Resize(new ResizeOptions { Mode = ResizeMode.Pad, Size = new Size(480, 600), PadColor = Color.FromPixel(Plate) }));
        using var ms = new MemoryStream();
        thumb.SaveAsJpeg(ms, new JpegEncoder { Quality = 82 });
        return ms.ToArray();
    }

    private static readonly Rgba32 Paper = new(0xFA, 0xF9, 0xF4);

    // The portrait on the left, the chosen pieces in a grid on the right. No text, so nothing to translate or misread.
    public static Image<Rgba32> LookBoard(byte[] portrait, IReadOnlyList<byte[]> pieces)
    {
        const int width = 1600, height = 1000, gutter = 32;
        var board = new Image<Rgba32>(width, height, Paper);
        using (var person = Load(portrait))
        {
            Place(board, person, new Rectangle(gutter, gutter, 620, height - 2 * gutter));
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
            Place(board, piece, new Rectangle(x, y, cellW, cellH));
        }
        return board;
    }

    private static void Place(Image<Rgba32> board, Image<Rgba32> source, Rectangle area)
    {
        using var fitted = source.Clone(x => x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(area.Width, area.Height) }));
        var at = new Point(area.X + (area.Width - fitted.Width) / 2, area.Y + (area.Height - fitted.Height) / 2);
        board.Mutate(x => x.DrawImage(fitted, at, 1f));
    }

    public static byte[] ToPng(byte[] bytes)
    {
        using var image = Load(bytes);
        if (Math.Max(image.Width, image.Height) > 1536)
            image.Mutate(x => x.Resize(new ResizeOptions { Mode = ResizeMode.Max, Size = new Size(1536, 1536) }));
        using var ms = new MemoryStream();
        image.SaveAsPng(ms);
        return ms.ToArray();
    }

    public static async Task SaveJpegAsync(Image image, Stream output, CancellationToken ct) =>
        await image.SaveAsJpegAsync(output, new JpegEncoder { Quality = 90 }, ct);

    // Estimate the background from the border, then treat pixels that differ from it as garment.
    private static (Rgba32 Background, bool[,] Mask, Rectangle Bounds) Segment(Image<Rgba32> image)
    {
        int w = image.Width, h = image.Height;
        var step = Math.Max(1, Math.Min(w, h) / 200);
        var border = new List<Rgba32>();
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < h; y += step)
            {
                var row = rows.GetRowSpan(y);
                var edgeRow = y < h * 0.04 || y > h * 0.96;
                for (var x = 0; x < w; x += step)
                {
                    if (edgeRow || x < w * 0.04 || x > w * 0.96) border.Add(row[x]);
                }
            }
        });
        var bg = Median(border);
        var threshold = Math.Max(28, Spread(border, bg) * 2.2);

        var mask = new bool[w, h];
        int minX = w, minY = h, maxX = 0, maxY = 0, count = 0;
        image.ProcessPixelRows(rows =>
        {
            for (var y = 0; y < h; y++)
            {
                var row = rows.GetRowSpan(y);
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
        });

        // If almost nothing (or almost everything) separates from the background, fall back to the whole frame.
        var coverage = count / (double)(w * h);
        if (coverage < 0.02 || coverage > 0.92 || maxX <= minX || maxY <= minY)
            return (bg, mask, new Rectangle(0, 0, w, h));
        return (bg, mask, Rectangle.FromLTRB(minX, minY, maxX + 1, maxY + 1));
    }

    public static (Image<Rgba32> Image, string Notes) Catalogue(Image<Rgba32> source, EditOptions options)
    {
        var notes = new List<string>();
        using var working = source.Clone(_ => { });
        if (options.Rotate != 0)
        {
            working.Mutate(x => x.Rotate(options.Rotate));
            notes.Add($"Rotated {(options.Rotate > 0 ? "right" : "left")}.");
        }

        var (bg, mask, bounds) = Segment(working);
        var separated = bounds.Width < working.Width || bounds.Height < working.Height;
        var replace = options.ReplaceBackground && separated;

        // White balance from the background: a neutral surface should read as neutral.
        var avg = (bg.R + bg.G + bg.B) / 3.0;
        var (gainR, gainG, gainB) = (Clamp(avg / Math.Max(1, (double)bg.R)), Clamp(avg / Math.Max(1, (double)bg.G)), Clamp(avg / Math.Max(1, (double)bg.B)));
        if (options.Warmth != 0) { gainR *= 1 + options.Warmth; gainB *= 1 - options.Warmth; }

        var cutout = new Image<Rgba32>(bounds.Width, bounds.Height);
        working.ProcessPixelRows(cutout, (src, dst) =>
        {
            for (var y = 0; y < bounds.Height; y++)
            {
                var s = src.GetRowSpan(bounds.Y + y);
                var d = dst.GetRowSpan(y);
                for (var x = 0; x < bounds.Width; x++)
                {
                    var p = s[bounds.X + x];
                    var r = p.R * gainR; var g = p.G * gainG; var b = p.B * gainB;
                    if (options.Brightness != 0) { r += 255 * options.Brightness; g += 255 * options.Brightness; b += 255 * options.Brightness; }
                    var inside = mask[bounds.X + x, bounds.Y + y];
                    var alpha = replace ? (inside ? 255 : Feather(mask, bounds.X + x, bounds.Y + y)) : 255;
                    d[x] = new Rgba32(ToByte(r), ToByte(g), ToByte(b), (byte)alpha);
                }
            }
        });
        if (replace) notes.Add("Placed on a neutral background with a soft shadow.");
        else if (!separated) notes.Add("The garment couldn't be separated from a busy background, so the background was kept.");
        else notes.Add("Kept the original background.");
        notes.Add("Colour balanced against the background.");

        // Compose onto a 4:5 plate with matched margins and the whole piece in frame.
        const int outW = 1600, outH = 2000;
        var usableW = outW * (1 - 2 * options.Margin);
        var usableH = outH * (1 - 2 * options.Margin);
        var scale = Math.Min(usableW / cutout.Width, usableH / cutout.Height);
        var size = new Size(Math.Max(1, (int)(cutout.Width * scale)), Math.Max(1, (int)(cutout.Height * scale)));
        cutout.Mutate(x => x.Resize(size));
        var origin = new Point((outW - size.Width) / 2, (outH - size.Height) / 2);

        var canvas = new Image<Rgba32>(outW, outH, replace ? Plate : bg);
        if (replace)
        {
            // Natural shadow: a blurred, offset silhouette at low opacity.
            using var shadow = cutout.Clone(x => x.ProcessPixelRowsAsVector4(row =>
            {
                for (var i = 0; i < row.Length; i++) row[i] = new System.Numerics.Vector4(0.25f, 0.2f, 0.15f, row[i].W * (options.Presentation == "shaped" ? 0.32f : 0.22f));
            }).GaussianBlur(options.Presentation == "shaped" ? 28 : 16));
            var offset = options.Presentation == "shaped" ? new Point(0, 24) : new Point(6, 14);
            canvas.Mutate(x => x.DrawImage(shadow, new Point(origin.X + offset.X, origin.Y + offset.Y), 1f));
        }
        canvas.Mutate(x => x.DrawImage(cutout, origin, 1f));
        cutout.Dispose();

        notes.Add(options.Margin > 0.12 ? "Looser crop." : options.Margin < 0.08 ? "Tighter crop." : "Centred with even margins.");
        if (options.Presentation == "shaped") notes.Add("Deeper shadow for a gently shaped look.");
        if (options.Unsupported is { Count: > 0 })
            notes.Add($"Not available without an image model: {string.Join(", ", options.Unsupported)}.");
        return (canvas, string.Join(' ', notes));
    }

    public static PhotoAnalysis Analyze(Image<Rgba32> image)
    {
        var (bg, mask, bounds) = Segment(image);
        var step = Math.Max(1, Math.Min(bounds.Width, bounds.Height) / 120);
        var samples = new List<Rgba32>();
        double gx = 0, gy = 0;
        image.ProcessPixelRows(rows =>
        {
            for (var y = bounds.Top + step; y < bounds.Bottom - step; y += step)
            {
                var row = rows.GetRowSpan(y);
                var up = rows.GetRowSpan(y - step);
                for (var x = bounds.Left + step; x < bounds.Right - step; x += step)
                {
                    if (!mask[x, y] && bounds.Width < image.Width) continue;
                    samples.Add(row[x]);
                    gx += Math.Abs(Luma(row[x]) - Luma(row[x - step]));
                    gy += Math.Abs(Luma(row[x]) - Luma(up[x]));
                }
            }
        });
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

    private static double Luma(Rgba32 p) => 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;
    private static double Distance(Rgba32 a, Rgba32 b) => Math.Sqrt(Math.Pow(a.R - b.R, 2) + Math.Pow(a.G - b.G, 2) + Math.Pow(a.B - b.B, 2));
    private static double Clamp(double gain) => Math.Clamp(gain, 0.85, 1.18);
    private static byte ToByte(double v) => (byte)Math.Clamp(Math.Round(v), 0, 255);

    private static Rgba32 Median(List<Rgba32> pixels)
    {
        static byte M(IEnumerable<byte> v) { var s = v.Order().ToArray(); return s[s.Length / 2]; }
        return new Rgba32(M(pixels.Select(p => p.R)), M(pixels.Select(p => p.G)), M(pixels.Select(p => p.B)));
    }

    private static double Spread(List<Rgba32> pixels, Rgba32 center)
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
    private static readonly (string Name, Rgba32 Color)[] Palette =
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

    public static (string Name, double Distance) Nearest(Rgba32 c)
    {
        var best = Palette.MinBy(p => Weighted(c, p.Color));
        return (best.Name, Math.Sqrt(Weighted(c, best.Color)));
    }

    // Redmean distance: cheap and closer to perception than plain RGB.
    private static double Weighted(Rgba32 a, Rgba32 b)
    {
        var rm = (a.R + b.R) / 2.0;
        double dr = a.R - b.R, dg = a.G - b.G, db = a.B - b.B;
        return (2 + rm / 256) * dr * dr + 4 * dg * dg + (2 + (255 - rm) / 256) * db * db;
    }
}
