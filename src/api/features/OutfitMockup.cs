using SkiaSharp;

namespace Cloakroom.Api;

// A look drawn as it's worn on an invisible body: each piece trimmed to its outline, scaled to a real garment size and placed
// where it sits on a person. Sizes are in centimeters on a 178 cm figure, measured down from the top of the head, with x = 0
// on the body's center line. Nothing here knows about the database, so the layout is testable on plain shapes.
public static class OutfitMockup
{
    public const int Version = 4;
    public const int CanvasWidth = 960, CanvasHeight = 1200;

    // Body landmarks, in centimeters from the top of the head.
    public const float NeckY = 24, ShoulderY = 28, WaistY = 76, HipY = 92, FloorY = 178;

    private const float SideBox = 16, TileBox = 26, Gap = 5;

    // A folded packshot is drawn without its top: the inside of the collar band, where the label is.
    public const float FoldedCrop = 0.16f;

    // How wide a front torso is, and the most a piece can spread sleeve to sleeve, so a wide photo can't make a giant.
    private const float TorsoWidth = 42, TopSpread = 66, OuterSpread = 68, CoatSpread = 74;

    private static readonly System.Text.RegularExpressions.Regex Blazer = new(@"\b(?:blazer|sport ?coat|suit jacket)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex Coat = new(@"\b(?:(?:top|over|trench|pea|great|car|duffel|duster|wool)? ?coat|trench|mac|chesterfield)\b",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // What a piece's name says it is when its category is broader: a "Wool topcoat" filed as a jacket hangs like a coat.
    public static string? KindFromName(string? name) =>
        Blazer.IsMatch(name ?? "") ? "blazer" : Coat.IsMatch(name ?? "") ? "coat" : null;

    public static MockupLayout Layout(IReadOnlyList<MockupSpec> specs)
    {
        var placements = new List<MockupPlacement>();
        var side = new List<(int Index, float Box)>();
        var used = new HashSet<int>();
        int? Pick(Func<MockupSpec, bool> match)
        {
            for (var i = 0; i < specs.Count; i++)
                if (specs[i].Shape.Cutout && !used.Contains(i) && match(specs[i])) { used.Add(i); return i; }
            return null;
        }

        var dress = Pick(s => s.Slot == "dress" || s.Slot == "swim" && s.Shape.Aspect >= 1.1f);
        var suit = Pick(s => s.Slot == "suit");
        var top = Pick(s => s.Slot == "top");
        var layer = Pick(s => s.Slot == "layer");
        var outer = Pick(s => s.Slot == "outerwear");
        // A one-piece under a dress would vanish under it, so it waits beside the figure instead.
        var bottom = Pick(s => s.Slot == "bottom" || s.Slot == "swim" && (dress is null || s.Shape.Aspect < 1.1f));
        var shoes = Pick(s => s.Slot == "shoes");
        var belt = Pick(s => s.Is("belt") && s.Shape.Width >= s.Shape.Height * 3.5f);
        var tie = Pick(s => s.Is("tie") && s.Shape.Aspect >= 2.5f);
        var bowTie = Pick(s => s.Is("bow tie"));
        var hat = Pick(s => s.Is("hat", "cap", "beanie"));
        var glasses = Pick(s => s.Is("sunglasses", "glasses"));
        var scarf = Pick(s => s.Is("scarf") && s.Shape.Aspect >= 1.8f);
        var necklace = Pick(s => s.Is("necklace"));
        // A pair photographed side by side hangs either side of the head.
        var earrings = Pick(s => s.Is("earrings") && s.Shape.Width >= s.Shape.Height * 1.2f);
        var watch = Pick(s => s.Is("watch", "watch band"));
        var bracelet = Pick(s => s.Is("bracelet"));
        var bag = Pick(s => s.Slot == "bag");

        // A suit photographed whole (jacket over trousers) runs shoulder to ankle. One that shows only the jacket is worn like a blazer.
        var fullSuit = suit is { } su && specs[su].Shape.Aspect >= 1.7f;
        if (suit is { } jacketOnly && !fullSuit)
        {
            if (outer is null) outer = jacketOnly;
            else side.Add((jacketOnly, TileBox));
            suit = null;
        }
        var outerSpec = outer is { } o ? specs[o] : null;
        var tailored = outerSpec?.Is("blazer", "suit jacket", "suit") == true;
        // A belt in the look tucks the top in even when its photo can't be drawn, and so does a dress shirt with trousers.
        var tucked = belt is not null || specs.Any(s => s.Is("belt")) || tie is not null || bowTie is not null || fullSuit
            || tailored && top is { } t0 && specs[t0].Is("shirt", "blouse", "long sleeve shirt")
            || top is { } t1 && specs[t1].Is("shirt", "blouse") && bottom is { } b0 && specs[b0].Is("pants", "suit pants", "trousers", "chinos", "skirt");
        tucked &= dress is null && bottom is not null;

        SKRect? topRect = null, layerRect = null, outerRect = null, bottomRect = null, dressRect = null, suitRect = null;

        if (dress is { } d)
        {
            var spec = specs[d];
            var narrowest = spec.Shape.NarrowestSpan(0.15f, 0.45f);
            var swim = spec.Slot == "swim";
            var scale = (swim ? 30f : 34f) / Math.Max(1, narrowest * spec.Shape.Width);
            var height = Math.Clamp(spec.Shape.Height * scale, swim ? 55 : 75, swim ? 85 : 136);
            scale = height / spec.Shape.Height;
            dressRect = Centered(spec, scale, ShoulderY - 4, spec.Shape.Center(0.05f, 0.2f));
            placements.Add(new(d, MockupRole.Figure, dressRect.Value, 25));
        }

        if (suit is { } s1)
        {
            var spec = specs[s1];
            var scale = (FloorY - 8 - (NeckY - 2)) / spec.Shape.Height;
            suitRect = Centered(spec, scale, NeckY - 2, spec.Shape.Center(0.02f, 0.12f));
        }

        // A folded top under something else is shown only in its opening. Otherwise it's worn at the neck, as wide as a torso.
        var topCovered = layer is not null || outer is not null;
        if (top is { } tp)
        {
            var spec = specs[tp];
            var length = spec.Is("shirt", "long sleeve shirt") ? 76 : spec.Is("blouse") ? 66 : spec.Is("t-shirt", "tee", "polo", "running shirt", "athletic top", "jersey") ? 70 : 72;
            var placement = spec.Shape.Folded
                ? Folded(tp, spec, topCovered ? NeckY - 1 : NeckY - 2, tucked ? WaistY + 5 : NeckY - 2 + length - 4, topCovered, tucked ? 20 : 25)
                : new(tp, MockupRole.Figure, Centered(spec, Scale(spec, length, TopSpread), NeckY - 2, spec.Shape.Center(0.02f, 0.15f)), tucked ? 20 : 25);
            topRect = placement.Rect;
            placements.Add(placement with { KeepAboveY = tucked ? WaistY + 3 : null });
        }

        if (bottom is { } b)
        {
            var spec = specs[b];
            var waist = Math.Max(0.05f, spec.Shape.SpanWidth(0.02f)) * spec.Shape.Width;
            float scale;
            if (spec.Is("shorts", "running shorts", "athletic shorts", "bike shorts") || spec.Slot == "swim")
                scale = Math.Clamp(40 / waist, 30 / spec.Shape.Height, 65 / spec.Shape.Height);
            else if (spec.Is("skirt"))
                scale = Math.Clamp(36 / waist, 35 / spec.Shape.Height, 105 / spec.Shape.Height);
            else
            {
                var length = spec.Is("leggings", "tights", "running tights") ? FloorY - 5 - WaistY : FloorY - 8 - WaistY;
                // Trust the length, unless that makes the waist implausible for an adult.
                scale = Math.Clamp(length / spec.Shape.Height, 32 / waist, 46 / waist);
            }
            bottomRect = Centered(spec, scale, WaistY, spec.Shape.Center(0.01f, 0.04f));
            placements.Add(new(b, MockupRole.Figure, bottomRect.Value, tucked ? 25 : 20));
        }

        if (suitRect is { } sr) placements.Add(new(suit!.Value, MockupRole.Figure, sr, 26));

        if (shoes is { } sh)
        {
            var spec = specs[sh];
            var (length, height) = spec.Is("boots", "hiking boots") ? (30f, 22f) : spec.Is("heels") ? (24f, 16f) : (29f, 14f);
            var scale = Math.Min(length / spec.Shape.Width, height / spec.Shape.Height);
            var w = spec.Shape.Width * scale;
            var h = spec.Shape.Height * scale;
            if (spec.Shape.Width >= spec.Shape.Height * 1.1f)
            {
                // A shoe in profile: show the pair, the far one a step toward the toe and a touch darker.
                var toeRight = spec.Shape.ToeRight;
                var dx = w * 0.32f * (toeRight ? 1 : -1);
                var x = -(w + Math.Abs(dx)) / 2 + (toeRight ? 0 : Math.Abs(dx));
                placements.Add(new(sh, MockupRole.Figure, SKRect.Create(x + dx, FloorY - h - 1.2f, w, h), 10) { Shade = 0.16f });
                placements.Add(new(sh, MockupRole.Figure, SKRect.Create(x, FloorY - h, w, h), 11));
            }
            else
            {
                var pair = Math.Min(30 / spec.Shape.Width, 20 / spec.Shape.Height);
                w = spec.Shape.Width * pair;
                h = spec.Shape.Height * pair;
                placements.Add(new(sh, MockupRole.Figure, SKRect.Create(-w / 2, FloorY - h, w, h), 11));
            }
        }

        if (layer is { } l)
        {
            var spec = specs[l];
            var length = spec.Is("hoodie") ? 76 : spec.Is("cardigan") ? 70 : 68;
            var y = spec.Is("hoodie") ? NeckY - 7 : top is null && dress is null ? NeckY - 2 : NeckY + 1;
            var placement = spec.Shape.Folded
                ? Folded(l, spec, outer is not null ? NeckY : y, y + length - 4, outer is not null, 30)
                : new(l, MockupRole.Figure, Centered(spec, Scale(spec, length, OuterSpread - 2), y, spec.Shape.Center(0.02f, 0.15f)), 30);
            layerRect = placement.Rect;
            var cut = spec.Is("cardigan") && !spec.Shape.Folded && (top is not null || dress is not null) ? Band(layerRect.Value, 4.5f, 6.5f) : null;
            placements.Add(placement with { Cut = cut });
            if (cut is not null && top is { } shown && specs[shown].Shape.Folded)
                Open(shown, cut, layerRect.Value.Bottom);
            if (top is { } under && specs[under].Is("shirt", "long sleeve shirt", "polo", "blouse") && cut is null && !spec.Is("hoodie"))
            {
                // A crew neck over a collared shirt: the collar sits on top.
                var t = topRect!.Value;
                placements.Add(new(under, MockupRole.Figure, t, 31)
                {
                    Source = specs[under].Shape.Folded ? new SKRect(0, FoldedCrop, 1, 1) : null,
                    Keep = [new(-8, t.Top - 1), new(8, t.Top - 1), new(5.5f, layerRect.Value.Top + 6), new(-5.5f, layerRect.Value.Top + 6)],
                });
            }
        }

        if (outer is { } ow)
        {
            var spec = specs[ow];
            var length = spec.Is("coat") ? 100 : spec.Is("parka") ? 86 : spec.Is("rain jacket") ? 80 : spec.Is("blazer", "suit jacket", "suit") ? 76
                : spec.Is("vest") ? 62 : spec.Is("running jacket") ? 70 : 74;
            var y = spec.Is("coat", "parka") ? NeckY - 3 : NeckY - 2;
            outerRect = Centered(spec, spec.Is("vest", "gilet") ? length / spec.Shape.Height : Scale(spec, length, spec.Is("coat", "parka") ? CoatSpread : OuterSpread), y, spec.Shape.Center(0.02f, 0.15f));
            SKPoint[]? cut = null;
            if (top is not null || layer is not null || dress is not null)
                cut = tailored ? Vee(outerRect.Value, 6.5f, 0.42f) : spec.Is("coat") ? Band(outerRect.Value, 6.5f, 11) : Band(outerRect.Value, 6, 9);
            placements.Add(new(ow, MockupRole.Figure, outerRect.Value, 40) { Cut = cut });
            // A folded piece right under it shows through its opening, and no lower than its hem.
            if (cut is not null && (layer is { } fl && specs[fl].Shape.Folded ? fl : layer is null && top is { } ft && specs[ft].Shape.Folded ? ft : (int?)null) is { } inner)
                Open(inner, cut, outerRect.Value.Bottom);
        }

        if (tie is { } ti)
        {
            var spec = specs[ti];
            placements.Add(new(ti, MockupRole.Figure, Centered(spec, 56 / spec.Shape.Height, NeckY + 1, spec.Shape.Center(0, 0.1f)), 28));
        }
        if (bowTie is { } bt)
        {
            var spec = specs[bt];
            placements.Add(new(bt, MockupRole.Figure, Centered(spec, 11 / spec.Shape.Width, NeckY + 1.5f, 0.5f), 32));
        }
        if (necklace is { } nk)
        {
            var spec = specs[nk];
            placements.Add(new(nk, MockupRole.Figure, Centered(spec, 17 / spec.Shape.Width, NeckY + 1.5f, 0.5f), 29));
        }

        if (belt is { } bl && bottomRect is { } br)
        {
            var spec = specs[bl];
            var bottomSpec = specs[bottom!.Value];
            var waist = Math.Max(0.05f, bottomSpec.Shape.SpanWidth(0.02f)) * br.Width + 1.5f;
            var scale = 3.6f / spec.Shape.Height;
            var length = spec.Shape.Width * scale;
            var y = WaistY + 0.6f;
            var h = spec.Shape.Height * scale;
            var mirror = !spec.Shape.BuckleRight;
            if (length <= waist + 1)
                placements.Add(new(bl, MockupRole.Figure, SKRect.Create(-length / 2, y, length, h), 27) { Mirror = mirror });
            else
            {
                // Worn, a belt shows its buckle at the center and a stretch of strap either side.
                var buckle = Math.Clamp(spec.Shape.BuckleFraction, 0.05f, 0.22f) * length;
                var strap = waist / 2 - buckle / 2;
                var tail = strap / length;
                placements.Add(new(bl, MockupRole.Figure, SKRect.Create(buckle / 2 - 0.5f, y, strap + 0.5f, h), 27)
                { Mirror = mirror, Source = new SKRect(0.42f, 0, 0.42f + tail, 1) });
                placements.Add(new(bl, MockupRole.Figure, SKRect.Create(-waist / 2, y, strap + buckle, h), 27)
                { Mirror = mirror, Source = new SKRect(1 - (strap + buckle) / length, 0, 1, 1) });
            }
        }
        else if (belt is { } coiled) side.Add((coiled, SideBox));

        // The outermost sleeve: a watch sits on the wearer's left wrist, which is on the viewer's right.
        var sleeve = (outer, outerRect) is ({ } oi, { } orr) ? (specs[oi], orr) : (layer, layerRect) is ({ } li, { } lr) ? (specs[li], lr)
            : (top, topRect) is ({ } ti2, { } tr) ? (specs[ti2], tr) : (dress, dressRect) is ({ } di, { } dr) ? (specs[di], dr) : ((MockupSpec, SKRect)?)null;
        SKPoint? Wrist(bool right)
        {
            if (sleeve is not { } sv) return null;
            var (spec, rect) = sv;
            var (fx, fy) = spec.Shape.Cuff(right);
            var x = rect.Left + fx * rect.Width;
            var y = rect.Top + fy * rect.Height;
            // Short sleeves stop above the wrist; the hand hangs by the hip.
            if (y < WaistY - 6) y = HipY + 2;
            return new(x, y);
        }
        if (watch is { } wa)
        {
            var spec = specs[wa];
            if (Wrist(true) is { } p)
            {
                var scale = 4.6f / Math.Min(spec.Shape.Width, spec.Shape.Height);
                var (w, h) = (spec.Shape.Width * scale, spec.Shape.Height * scale);
                placements.Add(new(wa, MockupRole.Figure, SKRect.Create(p.X - w / 2, p.Y - 2.5f - h / 2, w, h), 50));
            }
            else side.Add((wa, SideBox));
        }
        if (bracelet is { } bc)
        {
            var spec = specs[bc];
            if (Wrist(watch is null) is { } p)
            {
                var scale = 7f / spec.Shape.Width;
                var (w, h) = (spec.Shape.Width * scale, spec.Shape.Height * scale);
                placements.Add(new(bc, MockupRole.Figure, SKRect.Create(p.X - w / 2, p.Y - 1.5f - h / 2, w, h), 50));
            }
            else side.Add((bc, SideBox));
        }

        if (scarf is { } sc)
        {
            var spec = specs[sc];
            var rect = Centered(spec, 62 / spec.Shape.Height, NeckY - 1, 0.5f);
            rect.Offset(-3, 0);
            placements.Add(new(sc, MockupRole.Figure, rect, 45));
        }

        // There's no face to fill the space between a hat and a collar, so the head's pieces sit a small gap above the collar.
        var collar = new[] { dressRect, suitRect, topRect, layerRect, outerRect }.Where(r => r is not null).Select(r => r!.Value.Top).DefaultIfEmpty(NeckY - 2).Min();
        var head = Math.Clamp(collar - 4 - 13, 0, 8);
        if (hat is { } ht)
        {
            var spec = specs[ht];
            var (width, bottomY) = spec.Is("beanie") ? (21f, 13f) : spec.Is("cap") ? (22f, 12f) : (34f, 11.5f);
            bottomY += head;
            var scale = width / spec.Shape.Width;
            var h = spec.Shape.Height * scale;
            placements.Add(new(ht, MockupRole.Figure, SKRect.Create(-width / 2, bottomY - h, width, h), 60));
        }
        if (glasses is { } gl)
        {
            var spec = specs[gl];
            var scale = 14.5f / spec.Shape.Width;
            var h = spec.Shape.Height * scale;
            placements.Add(new(gl, MockupRole.Figure, SKRect.Create(-7.25f, 12.5f + head - h / 2, 14.5f, h), 61));
        }

        if (earrings is { } er)
        {
            var spec = specs[er];
            var scale = 16.5f / spec.Shape.Width;
            var h = spec.Shape.Height * scale;
            placements.Add(new(er, MockupRole.Figure, SKRect.Create(-8.25f, 12.5f + head, 16.5f, h), 59));
        }

        var figure = placements.Count == 0 ? SKRect.Empty : placements.Select(p => p.Rect).Aggregate(SKRect.Union);

        if (bag is { } bg)
        {
            var spec = specs[bg];
            var scale = Math.Min(36 / spec.Shape.Width, 38 / spec.Shape.Height);
            var (w, h) = (spec.Shape.Width * scale, spec.Shape.Height * scale);
            if (figure.IsEmpty) side.Add((bg, TileBox));
            else
            {
                var hand = Wrist(true)?.Y ?? HipY;
                var left = (outerRect ?? layerRect ?? topRect ?? dressRect ?? figure).Right - 3;
                placements.Add(new(bg, MockupRole.Figure, SKRect.Create(left, hand - 3, w, h), 55));
            }
        }

        // A pocket square needs a tailored jacket to sit in. Everything else left over goes beside the figure, except a photo
        // that isn't a cutout: its table or bedspread would come with it, and the look's own piece list already shows it.
        for (var i = 0; i < specs.Count; i++)
        {
            if (used.Contains(i) || side.Any(x => x.Index == i)) continue;
            var spec = specs[i];
            if (!spec.Shape.Cutout) continue;
            if (spec.Is("pocket square") && outerRect is { } jr && tailored)
            {
                var scale = 8 / spec.Shape.Width;
                placements.Add(new(i, MockupRole.Figure, SKRect.Create(jr.MidX + 8, jr.Top + 15, 8, spec.Shape.Height * scale), 41));
                continue;
            }
            side.Add((i, spec.Slot is "accessory" ? SideBox : TileBox));
        }

        // Pieces that aren't worn on the figure stack in columns to its left.
        if (side.Count > 0)
        {
            var columnRight = figure.IsEmpty ? 0 : figure.Left - Gap * 1.5f;
            var start = figure.IsEmpty ? 0 : ShoulderY - 4;
            var limit = figure.IsEmpty ? 90 : FloorY;
            var y = start;
            var columnWidth = 0f;
            foreach (var (index, box) in side.OrderByDescending(x => x.Box))
            {
                if (y + box > limit && y > start)
                {
                    columnRight -= columnWidth + Gap;
                    columnWidth = 0;
                    y = start;
                }
                var spec = specs[index];
                var scale = box / Math.Max(spec.Shape.Width, spec.Shape.Height);
                var (w, h) = (spec.Shape.Width * scale, spec.Shape.Height * scale);
                placements.Add(new(index, MockupRole.Side, SKRect.Create(columnRight - box / 2 - w / 2, y + (box - h) / 2, w, h), 70));
                columnWidth = Math.Max(columnWidth, box);
                y += box + Gap;
            }
        }

        // Sleeves of what's underneath tuck inside the sleeves over them; a vest has none to tuck into.
        var covers = new List<(int Z, MockupCover Cover)>();
        if (layer is { } cl && layerRect is { } clr && !specs[cl].Is("vest", "sweater vest", "gilet"))
            covers.Add((30, new MockupCover(cl, clr, specs[cl].Shape.Openings(clr, 8, 40))));
        // Nothing but legs hangs below a coat that reaches the hips.
        if (outer is { } co && outerRect is { } cor && !specs[co].Is("vest", "gilet"))
            covers.Add((40, new MockupCover(co, cor, specs[co].Shape.Openings(cor, 8, cor.Bottom >= HipY ? 0 : 40))));
        if (covers.Count > 0)
            for (var i = 0; i < placements.Count; i++)
            {
                var p = placements[i];
                if (p.Index != top && p.Index != layer || specs[p.Index].Shape.Folded) continue;
                var over = covers.Where(c => c.Z > p.Z).Select(c => c.Cover).ToList();
                if (over.Count > 0) placements[i] = p with { Within = over };
            }

        var bounds = placements.Count == 0 ? SKRect.Create(0, 0, 1, 1) : placements.Select(p => p.Rect).Aggregate(SKRect.Union);
        var grounded = placements.Any(p => p.Role == MockupRole.Figure && specs[p.Index].Slot == "shoes");
        return new MockupLayout([.. placements.OrderBy(p => p.Z)], bounds, figure, grounded);

        // Places a piece at the given top edge with its center line (fx across the trimmed image) on the body's center.
        static SKRect Centered(MockupSpec spec, float scale, float top, float fx)
        {
            var w = spec.Shape.Width * scale;
            var h = spec.Shape.Height * scale;
            return SKRect.Create(-fx * w, top, w, h);
        }

        // Scales a piece to its length, unless that spreads it wider than a body could carry it.
        static float Scale(MockupSpec spec, float length, float spread) => Math.Min(length / spec.Shape.Height, spread / spec.Shape.Width);

        // A folded packshot is a rectangle with no sleeves. It loses the band at its top and is scaled whole (never stretched)
        // to run from the top line to the hem line, as wide as a torso or, when it's covered and only its front shows, wider.
        MockupPlacement Folded(int index, MockupSpec spec, float top, float hem, bool covered, int z)
        {
            var visible = spec.Shape.Height * (1 - FoldedCrop);
            var scale = (hem - top) / visible;
            scale = covered ? Math.Max(scale, TorsoWidth / spec.Shape.Width) : Math.Clamp(scale, (TorsoWidth - 2) / spec.Shape.Width, (TorsoWidth + 12) / spec.Shape.Width);
            var w = spec.Shape.Width * scale;
            var rect = SKRect.Create(-spec.Shape.Center(0.3f, 0.9f) * w, top, w, visible * scale);
            // Under something, it starts hidden and only the opening over it shows (see Open). A crew neck over it shows the collar.
            return new(index, MockupRole.Figure, rect, z) { Source = new SKRect(0, FoldedCrop, 1, 1), Keep = covered ? [] : null };
        }

        // Shows a folded piece only through the opening cut in the piece over it, down to that piece's hem.
        void Open(int index, SKPoint[] cut, float hem)
        {
            var i = placements.FindIndex(p => p.Index == index && p.Role == MockupRole.Figure);
            if (i < 0) return;
            var widened = cut.Select(p => new SKPoint(p.X + Math.Sign(p.X - cut.Average(c => c.X)) * 1f, p.Y)).ToArray();
            placements[i] = placements[i] with { Keep = Above(widened, hem - 0.5f) };
        }
    }

    // The part of a polygon above a line.
    private static SKPoint[] Above(SKPoint[] polygon, float y)
    {
        var result = new List<SKPoint>();
        for (var i = 0; i < polygon.Length; i++)
        {
            var a = polygon[i];
            var b = polygon[(i + 1) % polygon.Length];
            if (a.Y <= y) result.Add(a);
            if (a.Y <= y != b.Y <= y)
            {
                var t = (y - a.Y) / (b.Y - a.Y);
                result.Add(new(a.X + t * (b.X - a.X), y));
            }
        }
        return [.. result];
    }

    // An open front: a band down the middle that widens toward the hem.
    private static SKPoint[] Band(SKRect r, float neck, float hem) =>
        [new(r.MidX - neck, r.Top - 1), new(r.MidX + neck, r.Top - 1), new(r.MidX + hem, r.Bottom + 1), new(r.MidX - hem, r.Bottom + 1)];

    // A buttoned jacket's neckline: a V that closes at the top button.
    private static SKPoint[] Vee(SKRect r, float neck, float depth) =>
        [new(r.MidX - neck, r.Top - 1), new(r.MidX + neck, r.Top - 1), new(r.MidX, r.Top + depth * r.Height)];

    // Null when none of the pieces has a cutout to draw.
    public static byte[]? Render(IReadOnlyList<MockupSource> sources)
    {
        var prepared = new List<MockupImage>();
        try
        {
            foreach (var s in sources) prepared.Add(MockupImage.Prepare(s.Image, garment: s.Slot is "top" or "layer" or "outerwear" or "bottom" or "dress" or "suit" or "swim"));
            var specs = sources.Select((s, i) => new MockupSpec(s.Slot, s.Category, s.Kind, prepared[i].Shape)).ToList();
            var layout = Layout(specs);
            if (layout.Placements.Count == 0) return null;
            using var surface = SKSurface.Create(new SKImageInfo(CanvasWidth, CanvasHeight, SKColorType.Rgba8888, SKAlphaType.Premul));
            Draw(surface.Canvas, layout, prepared);
            using var image = surface.Snapshot();
            using var data = image.Encode(SKEncodedImageFormat.Webp, 86);
            return data.ToArray();
        }
        finally
        {
            foreach (var p in prepared) p.Dispose();
        }
    }

    private static readonly SKColor Plate = new(0xF2, 0xEE, 0xE6);

    private static void Draw(SKCanvas canvas, MockupLayout layout, IReadOnlyList<MockupImage> images)
    {
        canvas.Clear(Plate);
        var b = layout.Bounds;
        const float marginX = 56, marginY = 64;
        var scale = Math.Min((CanvasWidth - 2 * marginX) / b.Width, (CanvasHeight - 2 * marginY) / b.Height);
        scale = Math.Min(scale, 14);
        var ox = CanvasWidth / 2f - b.MidX * scale;
        var oy = CanvasHeight / 2f - b.MidY * scale;
        SKRect Map(SKRect r) => new(ox + r.Left * scale, oy + r.Top * scale, ox + r.Right * scale, oy + r.Bottom * scale);
        SKPoint MapPoint(SKPoint p) => new(ox + p.X * scale, oy + p.Y * scale);
        var sampling = new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);

        if (layout.Grounded)
        {
            var feet = layout.Placements.Where(p => p.Role == MockupRole.Figure && p.Z is 10 or 11).Select(p => p.Rect).Aggregate(SKRect.Union);
            var floor = Map(SKRect.Create(feet.Left - 4, FloorY - 1.6f, feet.Width + 8, 3.2f));
            using var shade = new SKPaint { IsAntialias = true };
            shade.Shader = SKShader.CreateRadialGradient(new SKPoint(floor.MidX, floor.MidY), floor.Width / 2,
                [new SKColor(31, 29, 26, 46), new SKColor(31, 29, 26, 0)], SKShaderTileMode.Clamp);
            canvas.Save();
            canvas.Scale(1, floor.Height / floor.Width, floor.MidX, floor.MidY);
            canvas.DrawCircle(floor.MidX, floor.MidY, floor.Width / 2, shade);
            canvas.Restore();
        }

        foreach (var p in layout.Placements)
        {
            var image = images[p.Index];
            var dest = Map(p.Rect);
            if (image.Cutout is not { } cutout || p.Keep is { Length: 0 }) continue;

            using var layerPaint = new SKPaint();
            var lift = p.Role == MockupRole.Figure ? 0.28f : 0.18f;
            layerPaint.ImageFilter = SKImageFilter.CreateDropShadow(0, lift * scale, lift * 1.6f * scale, lift * 1.6f * scale, new SKColor(31, 29, 26, 52));
            canvas.SaveLayer(layerPaint);
            if (p.Keep is { } keep)
            {
                using var path = Polygon(keep, MapPoint);
                canvas.ClipPath(path, SKClipOperation.Intersect, true);
            }

            var src = p.Source ?? new SKRect(0, 0, 1, 1);
            if (p.Mirror) src = new SKRect(1 - src.Right, src.Top, 1 - src.Left, src.Bottom);
            var srcPx = new SKRect(src.Left * cutout.Width, src.Top * cutout.Height, src.Right * cutout.Width, src.Bottom * cutout.Height);
            canvas.Save();
            if (p.Mirror) canvas.Scale(-1, 1, dest.MidX, dest.MidY);
            using (var img = SKImage.FromBitmap(cutout))
            using (var paint = new SKPaint { IsAntialias = true })
            {
                canvas.DrawImage(img, srcPx, dest, sampling, paint);
            }
            canvas.Restore();

            if (p.Shade > 0)
            {
                using var shade = new SKPaint { Color = new SKColor(0, 0, 0, (byte)(p.Shade * 255)), BlendMode = SKBlendMode.SrcATop };
                canvas.DrawRect(dest, shade);
            }
            using var erase = new SKPaint { BlendMode = SKBlendMode.DstOut, IsAntialias = true, Color = SKColors.Black };
            if (p.Cut is { } cut)
            {
                using var path = Polygon(cut, MapPoint);
                erase.MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.18f * scale);
                canvas.DrawPath(path, erase);
                erase.MaskFilter = null;
            }
            if (p.KeepAboveY is { } keepAbove)
            {
                var y = oy + keepAbove * scale;
                canvas.DrawRect(new SKRect(dest.Left - 2, y, dest.Right + 2, dest.Bottom + 2), erase);
            }
            foreach (var cover in p.Within ?? [])
            {
                if (images[cover.Index].Cutout is not { } coverImage) continue;
                using var keepPaint = new SKPaint { BlendMode = SKBlendMode.DstIn };
                canvas.SaveLayer(keepPaint);
                using (var img = SKImage.FromBitmap(coverImage))
                    canvas.DrawImage(img, Map(cover.Rect), sampling);
                using var fill = new SKPaint { IsAntialias = true, Color = SKColors.Black };
                foreach (var extra in cover.Extra)
                {
                    using var path = Polygon(extra, MapPoint);
                    canvas.DrawPath(path, fill);
                }
                canvas.Restore();
            }
            canvas.Restore();
        }
    }

    private static SKPath Polygon(SKPoint[] points, Func<SKPoint, SKPoint> map)
    {
        using var builder = new SKPathBuilder();
        for (var i = 0; i < points.Length; i++)
        {
            var p = map(points[i]);
            if (i == 0) builder.MoveTo(p);
            else builder.LineTo(p);
        }
        builder.Close();
        return builder.Detach();
    }
}

public enum MockupRole { Figure, Side }

// Kind is the specific accessory ("tie", "watch") when the category alone doesn't say.
public sealed record MockupSource(string Slot, string Category, string? Kind, byte[] Image);

public sealed record MockupSpec(string Slot, string Category, string? Kind, MockupShape Shape)
{
    public bool Is(params string[] names)
    {
        var c = (Category ?? "").Trim().ToLowerInvariant();
        var k = (Kind ?? "").Trim().ToLowerInvariant();
        return names.Any(n => c == n || k == n);
    }
}

// Rect is in body centimeters. Source is the part of the trimmed image to draw, as fractions. Keep clips the piece to a
// polygon (an empty one hides it), Cut erases one, KeepAboveY erases everything below a line (a tucked hem) and Shade darkens.
public sealed record MockupPlacement(int Index, MockupRole Role, SKRect Rect, int Z)
{
    public bool Mirror { get; init; }
    public float Shade { get; init; }
    public SKRect? Source { get; init; }
    public SKPoint[]? Keep { get; init; }
    public SKPoint[]? Cut { get; init; }
    public float? KeepAboveY { get; init; }
    // Under other garments, a piece only shows where they are (its collar and hem may peek past them).
    public IReadOnlyList<MockupCover>? Within { get; init; }
}

// A garment drawn over a piece: its image at Rect, widened by the Extra polygons (the neckline, and below the hem).
public sealed record MockupCover(int Index, SKRect Rect, IReadOnlyList<SKPoint[]> Extra);

public sealed record MockupLayout(IReadOnlyList<MockupPlacement> Placements, SKRect Bounds, SKRect Figure, bool Grounded);

// A piece's outline, measured from its trimmed image: the opaque span of each row and the opaque height of each column,
// in 64 bands, as fractions of the trimmed width and height. A row with nothing in it has a span of (-1, -1). Folded is a
// top photographed folded (a retail packshot): a solid block with no sleeves reaching out of it.
public sealed record MockupShape(float Width, float Height, bool Cutout, float[] Left, float[] Right, float[] Columns, bool Folded = false)
{
    public const int Bands = 64;

    public float Aspect => Height / Math.Max(1, Width);

    public static MockupShape Box(float width, float height, bool cutout = true, bool folded = false) =>
        new(width, height, cutout, new float[Bands], Enumerable.Repeat(1f, Bands).ToArray(), Enumerable.Repeat(1f, Bands).ToArray(), folded);

    private static int Row(float fy) => Math.Clamp((int)(fy * Bands), 0, Bands - 1);

    public float SpanWidth(float fy)
    {
        var r = Row(fy);
        return Left[r] < 0 ? 0 : Right[r] - Left[r];
    }

    // The middle of the rows between two heights, which for a garment is its center front even when the sleeves aren't symmetric.
    public float Center(float from, float to)
    {
        float sum = 0;
        var n = 0;
        for (var r = Row(from); r <= Row(to); r++)
        {
            if (Left[r] < 0) continue;
            sum += (Left[r] + Right[r]) / 2;
            n++;
        }
        return n == 0 ? 0.5f : sum / n;
    }

    public float NarrowestSpan(float from, float to)
    {
        var best = 1f;
        for (var r = Row(from); r <= Row(to); r++)
            if (Left[r] >= 0) best = Math.Min(best, Right[r] - Left[r]);
        return best;
    }

    // Where a sleeve ends: the lowest row that still reaches the outer edge on that side.
    public (float X, float Y) Cuff(bool right)
    {
        for (var r = Bands - 1; r >= 0; r--)
        {
            if (Left[r] < 0) continue;
            if (right ? Right[r] >= 0.86f : Left[r] <= 0.14f)
                return (right ? Right[r] - 0.05f : Left[r] + 0.05f, (r + 0.5f) / Bands);
        }
        return (right ? 0.9f : 0.1f, 0.85f);
    }

    // A shoe in profile is taller at the heel, so the toe is the lower end.
    public bool ToeRight => End(false) >= End(true);

    // A laid-out belt is taller at the buckle.
    public bool BuckleRight => End(true) >= End(false);

    public float BuckleFraction
    {
        get
        {
            var strap = Columns.Skip(Bands / 3).Take(Bands / 3).Order().ElementAt(Bands / 6);
            var right = BuckleRight;
            var n = 0;
            for (var i = 0; i < Bands / 3; i++)
            {
                if (Columns[right ? Bands - 1 - i : i] > strap * 1.3f) n = i + 1;
                else if (n > 0) break;
            }
            return n == 0 ? 0.12f : n / (float)Bands;
        }
    }

    // Where a garment drawn at rect lets what's under it show past its own pixels: the neckline (the rows near the top,
    // filled edge to edge and stretched up) and everything below the hem, as wide as the hem.
    public SKPoint[][] Openings(SKRect rect, float above, float below)
    {
        var rows = Enumerable.Range(0, Bands).Where(r => Left[r] >= 0).ToList();
        if (rows.Count == 0) return [];
        float X(float f) => rect.Left + f * rect.Width;
        float Y(int r) => rect.Top + (r + 0.5f) / Bands * rect.Height;
        var neck = rows.Where(r => r < Bands * 0.22f).ToList();
        var shapes = new List<SKPoint[]>();
        if (neck.Count > 0)
        {
            var points = new List<SKPoint> { new(X(Left[neck[0]]) - 3, rect.Top - above) };
            points.AddRange(neck.Select(r => new SKPoint(X(Left[r]), Y(r))));
            points.AddRange(neck.AsEnumerable().Reverse().Select(r => new SKPoint(X(Right[r]), Y(r))));
            points.Add(new(X(Right[neck[0]]) + 3, rect.Top - above));
            shapes.Add([.. points]);
        }
        var hem = rows[^1];
        shapes.Add([new(X(Left[hem]), Y(hem) - 1), new(X(Right[hem]), Y(hem) - 1), new(X(Right[hem]), rect.Bottom + below), new(X(Left[hem]), rect.Bottom + below)]);
        return [.. shapes];
    }

    private float End(bool right)
    {
        float sum = 0;
        for (var i = 0; i < Bands / 4; i++) sum += Columns[right ? Bands - 1 - i : i];
        return sum;
    }
}

// A decoded piece: the trimmed cutout when the photo has a transparent or plain background, otherwise the photo for a tile.
public sealed class MockupImage : IDisposable
{
    private const int MaxSide = 1000;

    public SKBitmap? Cutout { get; private init; }
    public required MockupShape Shape { get; init; }

    public void Dispose() => Cutout?.Dispose();

    // A garment's edges are cleaned of the backdrop left around them. Small things like chains and straps are left alone,
    // since most of a thin piece is edge.
    public static MockupImage Prepare(byte[] bytes, bool garment = false)
    {
        using var decoded = SKBitmap.Decode(bytes) ?? throw new InvalidOperationException("The photo couldn't be read.");
        using var bitmap = Normalize(decoded);
        var alpha = HasTransparentBorder(bitmap) ? AlphaMask(bitmap) : Segment(bitmap);
        var trimmed = alpha is null ? null : Trim(bitmap, alpha);
        if (trimmed is not null && garment)
        {
            var clean = Trim(trimmed, Defringe(trimmed));
            trimmed.Dispose();
            trimmed = clean;
        }
        if (trimmed is null) return new MockupImage { Shape = MockupShape.Box(bitmap.Width, bitmap.Height, cutout: false) };
        return new MockupImage { Cutout = trimmed, Shape = Measure(trimmed) };
    }

    // Takes off what's left of a backdrop around a cutout: faint pixels, and the pale, colorless, partly see-through halo
    // that reaches in from the outside. Only that halo goes, a little way in, so a cream or white garment keeps its edge.
    // Returns the cleaned alpha, and clears the color under it.
    public static byte[] Defringe(SKBitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height;
        var px = bitmap.GetPixelSpan().ToArray();
        var alpha = new byte[w * h];
        for (var i = 0; i < alpha.Length; i++) alpha[i] = px[i * 4 + 3] < 40 ? (byte)0 : px[i * 4 + 3];
        bool Halo(int i)
        {
            var a = alpha[i];
            if (a == 0 || a >= 235) return false;
            int r = px[i * 4] * 255 / a, g = px[i * 4 + 1] * 255 / a, b = px[i * 4 + 2] * 255 / a;
            return Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) <= 20 && (r * 3 + g * 6 + b) / 10 >= 140;
        }
        var limit = Math.Max(6, (int)Math.Round(Math.Max(w, h) * 0.03));
        var depth = new byte[w * h];
        var queue = new int[w * h];
        int head = 0, tail = 0;
        for (var i = 0; i < alpha.Length; i++)
        {
            int x = i % w, y = i / w;
            var outside = x == 0 || y == 0 || x == w - 1 || y == h - 1 || alpha[i - 1] == 0 || alpha[i + 1] == 0 || alpha[i - w] == 0 || alpha[i + w] == 0;
            if (outside && Halo(i))
            {
                depth[i] = 1;
                queue[tail++] = i;
            }
        }
        while (head < tail)
        {
            var i = queue[head++];
            if (depth[i] >= limit) continue;
            int x = i % w, y = i / w;
            void Next(int n)
            {
                if (depth[n] != 0 || !Halo(n)) return;
                depth[n] = (byte)(depth[i] + 1);
                queue[tail++] = n;
            }
            if (x > 0) Next(i - 1);
            if (x < w - 1) Next(i + 1);
            if (y > 0) Next(i - w);
            if (y < h - 1) Next(i + w);
        }
        for (var i = 0; i < tail; i++) alpha[queue[i]] = 0;
        return alpha;
    }

    private static SKBitmap Normalize(SKBitmap source)
    {
        var scale = Math.Min(1, MaxSide / (double)Math.Max(source.Width, source.Height));
        var info = new SKImageInfo(Math.Max(1, (int)Math.Round(source.Width * scale)), Math.Max(1, (int)Math.Round(source.Height * scale)), SKColorType.Rgba8888, SKAlphaType.Premul);
        var result = new SKBitmap(info);
        using var canvas = new SKCanvas(result);
        canvas.Clear(SKColors.Transparent);
        using var image = SKImage.FromBitmap(source);
        canvas.DrawImage(image, new SKRect(0, 0, info.Width, info.Height), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
        return result;
    }

    private static List<int> Border(int w, int h)
    {
        var step = Math.Max(1, (w + h) / 400);
        var list = new List<int>();
        for (var x = 0; x < w; x += step) { list.Add(x); list.Add((h - 1) * w + x); }
        for (var y = 0; y < h; y += step) { list.Add(y * w); list.Add(y * w + w - 1); }
        return list;
    }

    private static bool HasTransparentBorder(SKBitmap bitmap)
    {
        var px = bitmap.GetPixelSpan();
        var border = Border(bitmap.Width, bitmap.Height);
        var clear = 0;
        foreach (var i in border) if (px[i * 4 + 3] < 16) clear++;
        // A cutout cropped tight to the piece still has the backdrop clear along most of its edge.
        return clear >= border.Count * 0.35;
    }

    private static byte[] AlphaMask(SKBitmap bitmap)
    {
        var px = bitmap.GetPixelSpan();
        var mask = new byte[bitmap.Width * bitmap.Height];
        for (var i = 0; i < mask.Length; i++) mask[i] = px[i * 4 + 3];
        return mask;
    }

    // A product shot on a plain backdrop: flood the backdrop in from the border, and whatever it can't reach is the piece.
    // Returns null when the backdrop isn't plain enough to separate cleanly, so the photo is shown whole instead.
    private static byte[]? Segment(SKBitmap bitmap)
    {
        int w = bitmap.Width, h = bitmap.Height;
        var px = bitmap.GetPixelSpan().ToArray();
        var border = Border(w, h);
        var bg = new int[3];
        for (var c = 0; c < 3; c++) bg[c] = border.Select(i => (int)px[i * 4 + c]).Order().ElementAt(border.Count / 2);
        double Dist(int i)
        {
            int dr = px[i * 4] - bg[0], dg = px[i * 4 + 1] - bg[1], db = px[i * 4 + 2] - bg[2];
            return Math.Sqrt(dr * dr + dg * dg + db * db);
        }
        var spread = border.Select(Dist).Order().ElementAt(border.Count * 3 / 4);
        if (spread > 22) return null;
        var threshold = Math.Clamp(spread * 3 + 13, 13, 40);

        var background = new bool[w * h];
        var queue = new int[w * h];
        int head = 0, tail = 0;
        void Seed(int i)
        {
            if (background[i] || Dist(i) > threshold) return;
            background[i] = true;
            queue[tail++] = i;
        }
        for (var x = 0; x < w; x++) { Seed(x); Seed((h - 1) * w + x); }
        for (var y = 0; y < h; y++) { Seed(y * w); Seed(y * w + w - 1); }
        while (head < tail)
        {
            var i = queue[head++];
            int x = i % w, y = i / w;
            if (x > 0) Seed(i - 1);
            if (x < w - 1) Seed(i + 1);
            if (y > 0) Seed(i - w);
            if (y < h - 1) Seed(i + w);
        }

        // Product shots often carry a soft shadow (the backdrop, only darker) or a bright rim around the piece. Flood
        // those in too, the rim only a few pixels deep, and not at all if the piece is pale all the way in (a white shirt).
        bool Shadow(int i, double darkest, double tint)
        {
            double r = px[i * 4] / (double)Math.Max(1, bg[0]), g = px[i * 4 + 1] / (double)Math.Max(1, bg[1]), b = px[i * 4 + 2] / (double)Math.Max(1, bg[2]);
            var lo = Math.Min(r, Math.Min(g, b));
            var hi = Math.Max(r, Math.Max(g, b));
            // A shadow on a warm backdrop is a little warmer still, where a gray or stone piece is cooler.
            return lo > darkest && hi < 1.0 && hi - lo < tint && (tint < 0.05 || r >= b - 0.01);
        }
        var bgLuma = (bg[0] * 3 + bg[1] * 6 + bg[2]) / 10;
        bool Pale(int i)
        {
            int r = px[i * 4], g = px[i * 4 + 1], b = px[i * 4 + 2];
            return (r * 3 + g * 6 + b) / 10 > bgLuma + 4 && Math.Max(r, Math.Max(g, b)) - Math.Min(r, Math.Min(g, b)) < 24;
        }
        int Fringe(Func<int, bool> match, int limit, List<int> taken)
        {
            var depth = new Dictionary<int, int>();
            head = tail = 0;
            for (var i = 0; i < background.Length; i++)
            {
                if (!background[i]) continue;
                int x = i % w, y = i / w;
                void Edge(int n)
                {
                    if (background[n] || depth.ContainsKey(n) || !match(n)) return;
                    depth[n] = 1;
                    queue[tail++] = n;
                }
                if (x > 0) Edge(i - 1);
                if (x < w - 1) Edge(i + 1);
                if (y > 0) Edge(i - w);
                if (y < h - 1) Edge(i + w);
            }
            var deepest = 0;
            while (head < tail)
            {
                var i = queue[head++];
                var d = depth[i];
                taken.Add(i);
                if (d >= limit) { deepest++; continue; }
                int x = i % w, y = i / w;
                void Next(int n)
                {
                    if (background[n] || depth.ContainsKey(n) || !match(n)) return;
                    depth[n] = d + 1;
                    queue[tail++] = n;
                }
                if (x > 0) Next(i - 1);
                if (x < w - 1) Next(i + 1);
                if (y > 0) Next(i - w);
                if (y < h - 1) Next(i + w);
            }
            return deepest;
        }
        var shadow = new List<int>();
        Fringe(i => Shadow(i, 0.72, 0.035), 30, shadow);
        foreach (var i in shadow) background[i] = true;
        // The darker shadow right under a piece, as long as it's a band and not a whole region the color of one.
        var deep = new List<int>();
        var deepShadow = Fringe(i => Shadow(i, 0.55, 0.11), 30, deep);
        if (deepShadow < deep.Count * 0.012)
            foreach (var i in deep) background[i] = true;
        var rim = new List<int>();
        var paleDeep = Fringe(Pale, 10, rim);
        if (paleDeep < rim.Count * 0.04)
            foreach (var i in rim) background[i] = true;

        var mask = new byte[w * h];
        var count = 0;
        for (var i = 0; i < mask.Length; i++)
        {
            if (background[i]) continue;
            mask[i] = 255;
            count++;
        }
        var coverage = count / (double)mask.Length;
        if (coverage < 0.02 || coverage > 0.93) return null;

        // Keep the piece and anything at least a few percent of its size, so specks of noise don't widen the trim.
        var label = new int[w * h];
        var sizes = new List<int> { 0 };
        for (var start = 0; start < mask.Length; start++)
        {
            if (mask[start] == 0 || label[start] != 0) continue;
            var id = sizes.Count;
            var size = 0;
            head = tail = 0;
            queue[tail++] = start;
            label[start] = id;
            while (head < tail)
            {
                var i = queue[head++];
                size++;
                int x = i % w, y = i / w;
                void Visit(int n)
                {
                    if (mask[n] == 0 || label[n] != 0) return;
                    label[n] = id;
                    queue[tail++] = n;
                }
                if (x > 0) Visit(i - 1);
                if (x < w - 1) Visit(i + 1);
                if (y > 0) Visit(i - w);
                if (y < h - 1) Visit(i + w);
            }
            sizes.Add(size);
        }
        var largest = sizes.Max();
        for (var i = 0; i < mask.Length; i++)
            if (mask[i] != 0 && sizes[label[i]] < largest * 0.03) mask[i] = 0;

        // The outline: how far each piece pixel is from the backdrop, out to a narrow band.
        const int band = 10;
        var depth = new byte[w * h];
        head = tail = 0;
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0) continue;
            int x = i % w, y = i / w;
            if (x == 0 || y == 0 || x == w - 1 || y == h - 1 || mask[i - 1] == 0 || mask[i + 1] == 0 || mask[i - w] == 0 || mask[i + w] == 0)
            {
                depth[i] = 1;
                queue[tail++] = i;
            }
        }
        while (head < tail)
        {
            var i = queue[head++];
            if (depth[i] >= band) continue;
            int x = i % w, y = i / w;
            void Deeper(int n)
            {
                if (mask[n] == 0 || depth[n] != 0) return;
                depth[n] = (byte)(depth[i] + 1);
                queue[tail++] = n;
            }
            if (x > 0) Deeper(i - 1);
            if (x < w - 1) Deeper(i + 1);
            if (y > 0) Deeper(i - w);
            if (y < h - 1) Deeper(i + w);
        }

        var span = bitmap.GetPixelSpan();
        var alpha = new byte[w * h];
        for (var i = 0; i < mask.Length; i++)
        {
            if (mask[i] == 0) continue;
            var k = depth[i];
            if (k == 0)
            {
                alpha[i] = 255;
                continue;
            }
            // Near the edge, a pixel's distance from the backdrop color says how much of it is piece and how much backdrop.
            var a = Math.Clamp((Dist(i) - threshold * 0.6) / 52, 0, 1);
            a = Math.Max(a, (k - 1) / (double)(band - 1));
            if (a <= 0.02) continue;
            alpha[i] = (byte)Math.Round(a * 255);
            if (a < 1)
                for (var c = 0; c < 3; c++)
                    span[i * 4 + c] = (byte)Math.Clamp((px[i * 4 + c] - (1 - a) * bg[c]) / a, 0, 255);
        }
        return alpha;
    }

    private static SKBitmap? Trim(SKBitmap bitmap, byte[] alpha)
    {
        int w = bitmap.Width, h = bitmap.Height;
        int minX = w, minY = h, maxX = -1, maxY = -1;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                if (alpha[y * w + x] < 24) continue;
                if (x < minX) minX = x;
                if (x > maxX) maxX = x;
                if (y < minY) minY = y;
                if (y > maxY) maxY = y;
            }
        if (maxX - minX < 4 || maxY - minY < 4) return null;
        var tw = maxX - minX + 1;
        var th = maxY - minY + 1;
        var result = new SKBitmap(new SKImageInfo(tw, th, SKColorType.Rgba8888, SKAlphaType.Premul));
        var src = bitmap.GetPixelSpan();
        var dst = result.GetPixelSpan();
        for (var y = 0; y < th; y++)
            for (var x = 0; x < tw; x++)
            {
                var si = (minY + y) * w + minX + x;
                var di = (y * tw + x) * 4;
                var original = src[si * 4 + 3];
                var a = Math.Min(alpha[si], original);
                // Pixels are premultiplied, so lowering the alpha lowers the color with it.
                var f = original == 0 ? 0 : a / (float)original;
                dst[di] = (byte)(src[si * 4] * f);
                dst[di + 1] = (byte)(src[si * 4 + 1] * f);
                dst[di + 2] = (byte)(src[si * 4 + 2] * f);
                dst[di + 3] = a;
            }
        return result;
    }

    public static MockupShape Measure(SKBitmap trimmed)
    {
        int w = trimmed.Width, h = trimmed.Height;
        var px = trimmed.GetPixelSpan();
        const int bands = MockupShape.Bands;
        var left = new float[bands];
        var right = new float[bands];
        var columns = new float[bands];
        var solid = new float[bands];
        var span = Math.Max(1, w - 1);
        for (var r = 0; r < bands; r++)
        {
            var y = Math.Min(h - 1, (int)((r + 0.5f) * h / bands));
            int l = -1, rr = -1, n = 0;
            for (var x = 0; x < w; x++)
            {
                if (px[(y * w + x) * 4 + 3] < 64) continue;
                if (l < 0) l = x;
                rr = x;
                n++;
            }
            left[r] = l < 0 ? -1 : l / (float)span;
            right[r] = rr < 0 ? -1 : rr / (float)span;
            solid[r] = l < 0 ? 0 : n / (float)(rr - l + 1);
        }
        for (var c = 0; c < bands; c++)
        {
            var x = Math.Min(w - 1, (int)((c + 0.5f) * w / bands));
            var n = 0;
            for (var y = 0; y < h; y++) if (px[(y * w + x) * 4 + 3] >= 64) n++;
            columns[c] = n / (float)h;
        }
        return new MockupShape(w, h, true, left, right, columns, IsFolded(w, h, left, right, solid));
    }

    // Laid flat, a top's sleeves reach out past its body, at the shoulders or down its sides with a gap between. Folded, it's
    // a solid block about as wide from below the collar to the hem, and taller than it is wide or close to it.
    public static bool IsFolded(int w, int h, float[] left, float[] right, float[] solid)
    {
        var aspect = h / (float)Math.Max(1, w);
        if (aspect is < 0.8f or > 1.9f) return false;
        const int bands = MockupShape.Bands;
        var rows = Enumerable.Range((int)(bands * 0.22f), (int)(bands * 0.72f)).Where(r => left[r] >= 0).ToList();
        if (rows.Count < bands / 2) return false;
        var spans = rows.Select(r => right[r] - left[r]).ToList();
        return spans.Min() >= 0.86f * spans.Max() && spans.Max() >= 0.9f && rows.Average(r => solid[r]) >= 0.96f && rows.Min(r => solid[r]) >= 0.9f;
    }
}
