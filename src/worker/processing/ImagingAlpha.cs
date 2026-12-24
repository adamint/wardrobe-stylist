using SkiaSharp;

namespace Cloakroom.Worker;

// How clean a cutout's edge is, as shares of the item's area. Fragments: detached bits (floor, rug, backdrop patches).
// Holes: small see-through gaps inside the item. Halo: brightness jump between the outermost ring and the fabric just
// inside it (0 to 255). Haze: faint, half-transparent pixels away from the item, such as a leftover shadow.
public sealed record AlphaQuality(double Fragments, double Holes, double Halo, double Haze);

public static partial class Imaging
{
    // Pieces smaller than this share of the largest one are leftovers. A pair (shoes, socks) is two big pieces and stays.
    private const double FragmentShare = 0.15;
    // See-through gaps smaller than this share of the item are matting mistakes (a pale logo, a highlight) and get filled.
    private const double HoleShare = 0.025;

    // Cuts the item out of a generated photo on a plain backdrop. The backdrop's color is followed across the frame, so a
    // gradient doesn't leave a rim, and edge pixels are unmixed from it so no backdrop color shows as a light fringe.
    public static Photo Matte(Photo generated)
    {
        if (IsCutout(generated)) return Clean(generated);
        int w = generated.Width, h = generated.Height;
        var (_, mask, bounds) = Segment(generated, 12);
        // When nothing separates yet, the item would pass for backdrop in the field, so the border's color stands in for it.
        var plain = Median(BorderSample(generated));
        var field = bounds.Width < w || bounds.Height < h ? new BackgroundField(generated, mask) : null;
        (double R, double G, double B) Backdrop(int x, int y) => field?.At(x, y) ?? (plain.R, plain.G, plain.B);
        var src = generated.Pixels;
        var distance = new float[w * h];
        var core = new bool[w, h];
        var coreCount = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var p = src[y * w + x];
                var (r, g, b) = Backdrop(x, y);
                var d = (float)Math.Sqrt(Math.Pow(p.R - r, 2) + Math.Pow(p.G - g, 2) + Math.Pow(p.B - b, 2));
                distance[y * w + x] = d;
                if (d > 30) { core[x, y] = true; coreCount++; }
            }
        // A pale item on the pale backdrop only shows at a finer threshold, which an even backdrop allows.
        var threshold = 30.0;
        if (coreCount < w * h * 0.005)
        {
            var border = BorderSample(generated);
            threshold = Math.Clamp(Spread(border, Median(border)) * 3 + 3, 4, 30);
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                    core[x, y] = distance[y * w + x] > threshold;
        }
        core = KeepMain(core);
        FillHoles(core, HoleShare);

        var cut = Photo.Empty(w, h);
        var dst = cut.Pixels;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                int alpha;
                if (core[x, y]) alpha = 255;
                else if (Near(core, x, y, 2)) alpha = (int)Math.Round(Math.Clamp((distance[y * w + x] - threshold * 0.27) / (threshold * 0.73), 0, 1) * 255);
                else continue;
                if (alpha == 0) continue;
                var p = src[y * w + x];
                var (r, g, b) = Backdrop(x, y);
                dst[y * w + x] = Unmix(p, r, g, b, alpha);
            }
        cut.Changed();
        return cut;
    }

    // A cutout tidied up: detached bits and faint haze away from the item removed.
    internal static Photo Clean(Photo cutout)
    {
        int w = cutout.Width, h = cutout.Height;
        var copy = cutout.Clone();
        var pixels = copy.Pixels;
        var solid = new bool[w, h];
        var any = new bool[w, h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var a = pixels[y * w + x].A;
                solid[x, y] = a >= 128;
                any[x, y] = a >= 16;
            }
        var keep = KeepMain(any, solid);
        var near = Distances(solid, inside: false, cap: 4);
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                if (pixels[i].A == 0) continue;
                if (!keep[x, y] || (!solid[x, y] && near[i] > 3)) pixels[i] = default;
            }
        FillSeeThrough(pixels, w, h);
        copy.Changed();
        return copy;
    }

    // Image models sometimes leave small see-through patches inside a cutout (a pale heather patch, a highlight). Those
    // enclosed gaps are filled from the fabric around them, peeling inward one ring at a time.
    private static void FillSeeThrough(Span<Rgba> pixels, int w, int h)
    {
        var solid = new bool[w, h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                solid[x, y] = pixels[y * w + x].A >= 128;
        var filled = (bool[,])solid.Clone();
        FillHoles(filled, HoleShare);
        var todo = new List<int>();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                if (filled[x, y] && !solid[x, y]) todo.Add(y * w + x);
        while (todo.Count > 0)
        {
            var next = new List<int>();
            var done = new List<(int I, Rgba P)>();
            foreach (var i in todo)
            {
                int x = i % w, y = i / w;
                double r = 0, g = 0, b = 0; var n = 0;
                foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
                {
                    if (nx < 0 || ny < 0 || nx >= w || ny >= h || !solid[nx, ny]) continue;
                    var p = pixels[ny * w + nx];
                    r += p.R * 255.0 / p.A; g += p.G * 255.0 / p.A; b += p.B * 255.0 / p.A; n++;
                }
                if (n == 0) next.Add(i);
                else done.Add((i, new Rgba(ToByte(r / n), ToByte(g / n), ToByte(b / n))));
            }
            if (done.Count == 0) break;
            foreach (var (i, p) in done) { pixels[i] = p; solid[i % w, i / w] = true; }
            todo = next;
        }
    }

    // The garment cut out of an opaque photo on a plain surface, white-balanced with the given gains.
    private static Photo Cutout(Photo photo, Rgba bg, bool[,] mask, (double R, double G, double B) gains)
    {
        int w = photo.Width, h = photo.Height;
        var main = KeepMain(mask);
        FillHoles(main, HoleShare);
        var cut = Photo.Empty(w, h);
        var src = photo.Pixels;
        var dst = cut.Pixels;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var alpha = main[x, y] ? 255 : Near(main, x, y, 2) ? Feather(main, x, y) : 0;
                if (alpha == 0) continue;
                // Unmixed from the background, then white-balanced, then premultiplied again.
                var p = src[y * w + x];
                var k = alpha / 255.0;
                double F(double c, double bgc, double gain) => Math.Clamp((c - (1 - k) * bgc) / k, 0, 255) * gain;
                dst[y * w + x] = Premultiply(ToByte(F(p.R, bg.R, gains.R)), ToByte(F(p.G, bg.G, gains.G)), ToByte(F(p.B, bg.B, gains.B)), alpha);
            }
        cut.Changed();
        using (cut) return Clean(cut);
    }

    // The foreground color of a pixel that's alpha parts item over the background, premultiplied.
    private static Rgba Unmix(Rgba p, double bgR, double bgG, double bgB, int alpha)
    {
        if (alpha >= 255) return new Rgba(p.R, p.G, p.B);
        var a = alpha / 255.0;
        byte F(double c, double b) => ToByte((c - (1 - a) * b) / a);
        return Premultiply(F(p.R, bgR), F(p.G, bgG), F(p.B, bgB), alpha);
    }

    // Measures a cutout's edge on a small copy, so it stays cheap at catalog size.
    public static AlphaQuality Quality(Photo cutout)
    {
        using var small = cutout.ResizeToFit(400, 400);
        int w = small.Width, h = small.Height;
        var pixels = small.Pixels;
        var solid = new bool[w, h];
        var total = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                if (pixels[y * w + x].A >= 128) { solid[x, y] = true; total++; }
        if (total == 0) return new AlphaQuality(0, 0, 0, 0);

        var (labels, sizes) = Components(solid, true);
        var largest = sizes.Count == 0 ? 0 : sizes.Max();
        var fragments = sizes.Where(s => s < largest * FragmentShare).Sum();

        var (gapLabels, gapSizes) = Components(solid, false);
        var touching = new HashSet<int>();
        for (var x = 0; x < w; x++) { touching.Add(gapLabels[x, 0]); touching.Add(gapLabels[x, h - 1]); }
        for (var y = 0; y < h; y++) { touching.Add(gapLabels[0, y]); touching.Add(gapLabels[w - 1, y]); }
        var holes = gapSizes.Select((s, i) => (s, i)).Where(g => !touching.Contains(g.i) && g.s < total * HoleShare).Sum(g => g.s);

        var inner = Distances(solid, inside: true, cap: 6);
        var outer = Distances(solid, inside: false, cap: 4);
        double ring = 0, core = 0; int ringN = 0, coreN = 0, haze = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                var p = pixels[i];
                if (solid[x, y] && p.A >= 64 && labels[x, y] >= 0 && sizes[labels[x, y]] >= largest * FragmentShare)
                {
                    var l = Luma(p) * 255.0 / p.A;
                    if (inner[i] == 1) { ring += l; ringN++; }
                    else if (inner[i] is >= 3 and <= 5) { core += l; coreN++; }
                }
                else if (!solid[x, y] && p.A >= 16 && outer[i] >= 3) haze++;
            }
        var halo = ringN > 20 && coreN > 20 ? Math.Abs(ring / ringN - core / coreN) : 0;
        _ = labels;
        return new AlphaQuality(fragments / (double)total, holes / (double)total, halo, haze / (double)total);
    }

    // The mask with every piece smaller than FragmentShare of the largest removed. With seed, pieces are found in
    // `mask` but only count by their area in `seed`, so faint edges stay attached to the piece they belong to.
    private static bool[,] KeepMain(bool[,] mask, bool[,]? seed = null)
    {
        int w = mask.GetLength(0), h = mask.GetLength(1);
        var (labels, _) = Components(mask, true);
        var weight = new Dictionary<int, int>();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                if (labels[x, y] >= 0 && (seed?[x, y] ?? true))
                    weight[labels[x, y]] = weight.GetValueOrDefault(labels[x, y]) + 1;
        var result = new bool[w, h];
        if (weight.Count == 0) return result;
        var largest = weight.Values.Max();
        var kept = weight.Where(kv => kv.Value >= largest * FragmentShare).Select(kv => kv.Key).ToHashSet();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                result[x, y] = labels[x, y] >= 0 && kept.Contains(labels[x, y]);
        return result;
    }

    private static void FillHoles(bool[,] mask, double share)
    {
        int w = mask.GetLength(0), h = mask.GetLength(1);
        var area = 0;
        foreach (var v in mask) if (v) area++;
        var (labels, sizes) = Components(mask, false);
        var touching = new HashSet<int>();
        for (var x = 0; x < w; x++) { touching.Add(labels[x, 0]); touching.Add(labels[x, h - 1]); }
        for (var y = 0; y < h; y++) { touching.Add(labels[0, y]); touching.Add(labels[w - 1, y]); }
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var l = labels[x, y];
                if (l >= 0 && !touching.Contains(l) && sizes[l] < area * share) mask[x, y] = true;
            }
    }

    // 4-connected pieces of the pixels equal to `value`. Other pixels get -1.
    private static (int[,] Labels, List<int> Sizes) Components(bool[,] mask, bool value)
    {
        int w = mask.GetLength(0), h = mask.GetLength(1);
        var labels = new int[w, h];
        for (var y = 0; y < h; y++) for (var x = 0; x < w; x++) labels[x, y] = -1;
        var sizes = new List<int>();
        var stack = new Stack<(int, int)>();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                if (mask[x, y] != value || labels[x, y] >= 0) continue;
                var id = sizes.Count;
                var size = 0;
                labels[x, y] = id;
                stack.Push((x, y));
                while (stack.Count > 0)
                {
                    var (cx, cy) = stack.Pop();
                    size++;
                    foreach (var (nx, ny) in new[] { (cx + 1, cy), (cx - 1, cy), (cx, cy + 1), (cx, cy - 1) })
                    {
                        if (nx < 0 || ny < 0 || nx >= w || ny >= h || mask[nx, ny] != value || labels[nx, ny] >= 0) continue;
                        labels[nx, ny] = id;
                        stack.Push((nx, ny));
                    }
                }
                sizes.Add(size);
            }
        return (labels, sizes);
    }

    // Steps to the nearest pixel on the other side of the mask, up to cap. inside: for pixels in the mask; otherwise for those outside it.
    private static int[] Distances(bool[,] mask, bool inside, int cap)
    {
        int w = mask.GetLength(0), h = mask.GetLength(1);
        var d = new int[w * h];
        var queue = new Queue<int>();
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                if (mask[x, y] != inside) { d[i] = 0; queue.Enqueue(i); }
                else d[i] = int.MaxValue;
            }
        while (queue.Count > 0)
        {
            var i = queue.Dequeue();
            if (d[i] >= cap) continue;
            int x = i % w, y = i / w;
            foreach (var (nx, ny) in new[] { (x + 1, y), (x - 1, y), (x, y + 1), (x, y - 1) })
            {
                if (nx < 0 || ny < 0 || nx >= w || ny >= h) continue;
                var n = ny * w + nx;
                if (d[n] <= d[i] + 1) continue;
                d[n] = d[i] + 1;
                queue.Enqueue(n);
            }
        }
        for (var i = 0; i < d.Length; i++) if (d[i] == int.MaxValue) d[i] = cap + 1;
        return d;
    }

    private static bool Near(bool[,] mask, int x, int y, int radius)
    {
        int w = mask.GetLength(0), h = mask.GetLength(1);
        for (var dy = -radius; dy <= radius; dy++)
            for (var dx = -radius; dx <= radius; dx++)
            {
                int nx = x + dx, ny = y + dy;
                if (nx >= 0 && ny >= 0 && nx < w && ny < h && mask[nx, ny]) return true;
            }
        return false;
    }
}

// Image models tend to render heathered knits as flat solids. This copies the fine brightness variation of the fabric in a
// reference photo onto the generated fabric, at the same scale, so a heathered piece stays heathered without another model call.
// Only the main fabric changes; logos, cords and edges keep their pixels.
public static class TextureFidelity
{
    private const double MaxShift = 8;

    // Returns the fine-detail spread (in L*) of the reference and the generated fabric, and whether the generated one was changed.
    public static (double Reference, double Generated, bool Applied) Restore(Photo generated, Photo reference, bool referenceClean)
    {
        var genSegment = Imaging.SegmentGenerated(generated);
        if (ColorFidelity.Fabric(generated, genSegment) is not { } genFabric) return (0, 0, false);
        var genBounds = genSegment.Bounds;

        (double L, double A, double B)? refFabric;
        double refWidth;
        if (referenceClean)
        {
            var seg = Imaging.Segment(reference);
            refFabric = ColorFidelity.Fabric(reference, seg);
            refWidth = seg.Bounds.Width;
        }
        else
        {
            refFabric = ColorFidelity.CenterFabric(reference);
            var seg = Imaging.Segment(reference);
            refWidth = seg.Bounds.Width < reference.Width ? seg.Bounds.Width : reference.Width * 0.6;
        }
        if (refFabric is not { } rf) return (0, 0, false);

        var scale = Math.Clamp(genBounds.Width / Math.Max(1, refWidth), 0.2, 5);
        using var scaled = reference.Resize(Math.Max(8, (int)(reference.Width * scale)), Math.Max(8, (int)(reference.Height * scale)));
        var region = referenceClean
            ? Imaging.Segment(scaled).Bounds
            : SKRectI.Create((int)(scaled.Width * 0.25), (int)(scaled.Height * 0.25), (int)(scaled.Width * 0.5), (int)(scaled.Height * 0.5));
        var (refTile, refValues) = Residual(scaled, region, rf);
        var (_, genValues) = Residual(generated, genBounds, genFabric);
        if (refValues.Count < 200 || genValues.Count < 200) return (0, 0, false);
        var refStd = Std(refValues);
        var genStd = Std(genValues);
        if (refStd < 1.2 || refStd < genStd * 1.35) return (refStd, genStd, false);

        var k = Math.Clamp(Math.Sqrt(refStd * refStd - genStd * genStd) / refStd, 0, 1);
        var limit = 3 * refStd;
        int tw = region.Width, th = region.Height, w = generated.Width;
        var pixels = generated.Pixels;
        var mask = genSegment.Mask;
        for (var y = genBounds.Top; y < genBounds.Bottom; y++)
            for (var x = genBounds.Left; x < genBounds.Right; x++)
            {
                var p = pixels[y * w + x];
                if (!mask[x, y] || p.A < 250) continue;
                var lab = ColorFidelity.Lab(p);
                if (Distance(lab, genFabric) >= 16) continue;
                int tx = Mirror(x - genBounds.Left, tw), ty = Mirror(y - genBounds.Top, th);
                var r = refTile[ty * tw + tx];
                if (float.IsNaN(r)) r = refValues[(int)((uint)(x * 73856093 ^ y * 19349663) % (uint)refValues.Count)];
                var shift = Math.Clamp(k * Math.Clamp(r, -limit, limit), -MaxShift, MaxShift);
                var (nr, ng, nb) = ColorFidelity.Rgb(lab.L + shift, lab.A, lab.B);
                pixels[y * w + x] = new Rgba(nr, ng, nb, p.A);
            }
        generated.Changed();
        return (refStd, genStd, true);
    }

    private static int Mirror(int v, int size)
    {
        var m = v % (2 * size);
        return m < size ? m : 2 * size - 1 - m;
    }

    private static double Distance((double L, double A, double B) p, (double L, double A, double B) c) =>
        Math.Sqrt(Math.Pow(p.L - c.L, 2) + Math.Pow(p.A - c.A, 2) + Math.Pow(p.B - c.B, 2));

    private static double Std(List<float> v)
    {
        var mean = v.Average(x => (double)x);
        return Math.Sqrt(v.Average(x => Math.Pow(x - mean, 2)));
    }

    // L* minus its 5 × 5 average, where the whole window is fabric. Elsewhere NaN.
    private static (float[] Tile, List<float> Values) Residual(Photo image, SKRectI region, (double L, double A, double B) fabric)
    {
        int rw = region.Width, rh = region.Height, w = image.Width;
        var tile = new float[Math.Max(1, rw * rh)];
        Array.Fill(tile, float.NaN);
        var values = new List<float>();
        if (rw < 6 || rh < 6) return (tile, values);
        var pixels = image.Pixels;
        var l = new double[rw * rh];
        var ok = new int[rw * rh];
        for (var y = 0; y < rh; y++)
            for (var x = 0; x < rw; x++)
            {
                var p = pixels[(region.Top + y) * w + region.Left + x];
                if (p.A < 250) continue;
                var lab = ColorFidelity.Lab(p);
                l[y * rw + x] = lab.L;
                ok[y * rw + x] = Distance(lab, fabric) < 16 ? 1 : 0;
            }
        // Summed-area tables of L and of fabric pixels, for the 5 × 5 windows.
        var sl = new double[(rw + 1) * (rh + 1)];
        var so = new int[(rw + 1) * (rh + 1)];
        for (var y = 0; y < rh; y++)
            for (var x = 0; x < rw; x++)
            {
                var i = (y + 1) * (rw + 1) + x + 1;
                sl[i] = l[y * rw + x] + sl[i - 1] + sl[i - rw - 1] - sl[i - rw - 2];
                so[i] = ok[y * rw + x] + so[i - 1] + so[i - rw - 1] - so[i - rw - 2];
            }
        for (var y = 2; y < rh - 2; y++)
            for (var x = 2; x < rw - 2; x++)
            {
                int x0 = x - 2, y0 = y - 2, x1 = x + 3, y1 = y + 3;
                int A(int xx, int yy) => yy * (rw + 1) + xx;
                var count = so[A(x1, y1)] - so[A(x0, y1)] - so[A(x1, y0)] + so[A(x0, y0)];
                if (count < 25) continue;
                var sum = sl[A(x1, y1)] - sl[A(x0, y1)] - sl[A(x1, y0)] + sl[A(x0, y0)];
                var r = (float)(l[y * rw + x] - sum / 25);
                tile[y * rw + x] = r;
                values.Add(r);
            }
        return (tile, values);
    }
}
