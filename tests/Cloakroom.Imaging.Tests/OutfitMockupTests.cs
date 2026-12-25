using Cloakroom.Api;
using SkiaSharp;

namespace Cloakroom.ImagingTests;

public class OutfitMockupTests
{
    private static MockupSpec Piece(string slot, string category, float width, float height, string? kind = null, bool cutout = true, bool folded = false) =>
        new(slot, category, kind, MockupShape.Box(width, height, cutout, folded));

    private static MockupPlacement Only(MockupLayout layout, int index) => Assert.Single(layout.Placements, p => p.Index == index);

    [Fact]
    public void Separates_hang_from_the_neck_with_the_trousers_at_the_waist_and_the_shoes_on_the_floor()
    {
        var layout = OutfitMockup.Layout([
            Piece("top", "t-shirt", 500, 560),
            Piece("bottom", "trousers", 380, 900),
            Piece("shoes", "sneakers", 600, 280),
            Piece("accessory", "belt", 1000, 80),
            Piece("accessory", "watch", 200, 300),
        ]);

        var top = Only(layout, 0).Rect;
        var bottom = Only(layout, 1).Rect;
        var shoes = layout.Placements.Where(p => p.Index == 2).Select(p => p.Rect).ToList();
        var belt = layout.Placements.Where(p => p.Index == 3).Select(p => p.Rect).ToList();
        var watch = Only(layout, 4).Rect;

        Assert.Equal(OutfitMockup.NeckY - 2, top.Top, 0.01);
        Assert.Equal(70, top.Height, 0.01);
        Assert.Equal(0, top.MidX, 0.01);
        Assert.Equal(OutfitMockup.WaistY, bottom.Top, 0.01);
        Assert.Equal(OutfitMockup.FloorY - 8, bottom.Bottom, 0.01);
        // Trousers about 1.4 times the top's length, and a shoe about a third of the top's width.
        Assert.InRange(bottom.Height / top.Height, 1.3, 1.5);
        Assert.Equal(2, shoes.Count);
        Assert.Equal(OutfitMockup.FloorY, shoes.Max(s => s.Bottom), 0.01);
        Assert.InRange(shoes[0].Width / top.Width, 0.35, 0.6);
        // The belt sits on the trousers' waistband and is no wider than it.
        Assert.All(belt, b => Assert.InRange(b.Top, OutfitMockup.WaistY, OutfitMockup.WaistY + 1));
        Assert.True(belt.Min(b => b.Left) >= bottom.Left - 1 && belt.Max(b => b.Right) <= bottom.Right + 1);
        // A belt tucks the top in at the waist.
        Assert.Equal(OutfitMockup.WaistY + 3, Only(layout, 0).KeepAboveY);
        // A short sleeve leaves the watch at the hand, on the viewer's right, by the hip.
        Assert.True(watch.MidX > 0);
        Assert.InRange(watch.MidY, OutfitMockup.HipY - 4, OutfitMockup.HipY + 4);
        Assert.True(layout.Grounded);
        Assert.All(layout.Placements, p => Assert.Equal(MockupRole.Figure, p.Role));
    }

    [Fact]
    public void A_coat_goes_over_the_top_open_down_the_front_with_the_top_showing_only_inside_it()
    {
        var layout = OutfitMockup.Layout([
            Piece("top", "sweater", 520, 560),
            Piece("bottom", "jeans", 300, 900),
            Piece("outerwear", "coat", 560, 900),
        ]);

        var top = Only(layout, 0);
        var coat = Only(layout, 2);

        Assert.True(coat.Z > top.Z);
        Assert.Equal(100, coat.Rect.Height, 0.01);
        Assert.True(coat.Rect.Top < top.Rect.Top);
        Assert.NotNull(coat.Cut);
        Assert.Equal(2, Assert.Single(top.Within!).Index);
    }

    [Fact]
    public void A_dress_runs_from_the_shoulders_with_its_sandals_on_the_floor_and_a_swimsuit_beside_it()
    {
        var layout = OutfitMockup.Layout([
            Piece("dress", "dress", 400, 1000),
            Piece("shoes", "sandals", 600, 250),
            Piece("bag", "bag", 400, 300),
            Piece("swim", "swimsuit", 300, 520),
        ]);

        var dress = Only(layout, 0).Rect;
        var bag = Only(layout, 2).Rect;

        Assert.Equal(OutfitMockup.ShoulderY - 4, dress.Top, 0.01);
        Assert.InRange(dress.Height, 75, 136);
        Assert.Equal(0, dress.MidX, 0.01);
        Assert.Equal(OutfitMockup.FloorY, layout.Placements.Where(p => p.Index == 1).Max(p => p.Rect.Bottom), 0.01);
        // The bag hangs from the hand beside the dress.
        Assert.True(bag.Left > dress.MidX);
        Assert.InRange(bag.Top, OutfitMockup.WaistY, OutfitMockup.HipY + 16);
        // The swimsuit under it would be hidden, so it stands beside the figure.
        var swimsuit = Only(layout, 3);
        Assert.Equal(MockupRole.Side, swimsuit.Role);
        Assert.True(swimsuit.Rect.Right < dress.Left);
    }

    [Fact]
    public void A_whole_suit_runs_neck_to_ankle_over_the_shirt_with_the_tie_inside_the_lapels()
    {
        var layout = OutfitMockup.Layout([
            Piece("top", "shirt", 500, 620),
            Piece("suit", "suit", 500, 1100),
            Piece("accessory", "tie", 80, 600),
            Piece("shoes", "dress shoes", 600, 220),
        ]);

        var shirt = Only(layout, 0);
        var suit = Only(layout, 1);
        var tie = Only(layout, 2);

        Assert.Equal(OutfitMockup.NeckY - 2, suit.Rect.Top, 0.01);
        Assert.Equal(OutfitMockup.FloorY - 8, suit.Rect.Bottom, 0.01);
        Assert.True(suit.Z > shirt.Z && tie.Z > shirt.Z);
        Assert.Equal(0, tie.Rect.MidX, 0.01);
        Assert.Equal(OutfitMockup.FloorY, layout.Placements.Where(p => p.Index == 3).Max(p => p.Rect.Bottom), 0.01);
    }

    [Fact]
    public void A_suit_jacket_alone_is_worn_like_a_blazer()
    {
        var layout = OutfitMockup.Layout([Piece("top", "shirt", 500, 620), Piece("suit", "suit", 560, 650), Piece("bottom", "trousers", 300, 900)]);

        var jacket = Only(layout, 1);

        Assert.Equal(76, jacket.Rect.Height, 0.01);
        Assert.Equal(40, jacket.Z);
        Assert.NotNull(jacket.Cut);
    }

    [Fact]
    public void A_piece_without_a_cutout_is_left_out_rather_than_pasted_in_as_a_photo()
    {
        var layout = OutfitMockup.Layout([
            Piece("top", "t-shirt", 500, 560),
            Piece("bottom", "trousers", 300, 900),
            Piece("shoes", "sneakers", 600, 280, cutout: false),
            Piece("accessory", "gloves", 400, 300, cutout: false),
            Piece("accessory", "belt", 900, 300, cutout: false),
        ]);

        Assert.DoesNotContain(layout.Placements, p => p.Index is 2 or 3 or 4);
        Assert.All(layout.Placements, p => Assert.Equal(MockupRole.Figure, p.Role));
        // The belt still says the top is tucked in.
        Assert.Equal(OutfitMockup.WaistY + 3, Only(layout, 0).KeepAboveY);
        Assert.Empty(OutfitMockup.Layout([Piece("accessory", "gloves", 400, 300, cutout: false)]).Placements);
    }

    [Fact]
    public void A_folded_shirt_under_an_open_coat_shows_only_its_front_inside_the_opening_and_never_below_the_hem()
    {
        var layout = OutfitMockup.Layout([
            Piece("top", "shirt", 600, 820, folded: true),
            Piece("bottom", "trousers", 300, 900),
            Piece("outerwear", "jacket", 560, 900, kind: "coat"),
        ]);

        var shirt = Only(layout, 0);
        var coat = Only(layout, 2);

        // The collar band and its label are cropped off, and the shirt keeps its proportions.
        Assert.Equal(OutfitMockup.FoldedCrop, shirt.Source!.Value.Top, 0.001);
        Assert.Equal(600 / (820 * (1 - OutfitMockup.FoldedCrop)), shirt.Rect.Width / shirt.Rect.Height, 0.01);
        Assert.Equal(100, coat.Rect.Height, 0.01);
        Assert.NotNull(shirt.Keep);
        Assert.NotEmpty(shirt.Keep!);
        Assert.All(shirt.Keep!, p => Assert.True(p.Y <= coat.Rect.Bottom, $"{p.Y} is below the coat's hem at {coat.Rect.Bottom}"));
        // Only the opening shows: the kept area is no wider than the coat's cut, give or take a seam.
        var cut = coat.Cut!;
        Assert.InRange(shirt.Keep!.Max(p => p.X) - shirt.Keep!.Min(p => p.X), 0, cut.Max(p => p.X) - cut.Min(p => p.X) + 2.01);
    }

    [Fact]
    public void A_folded_tee_under_a_crew_sweater_shows_nothing_below_the_sweater()
    {
        var layout = OutfitMockup.Layout([
            Piece("top", "t-shirt", 600, 700, folded: true),
            Piece("layer", "sweater", 640, 620),
            Piece("bottom", "chinos", 300, 900),
        ]);

        var tee = layout.Placements.Where(p => p.Index == 0).ToList();
        var sweater = Only(layout, 1);

        Assert.All(tee, p => Assert.True(p.Keep is { } keep && keep.All(k => k.Y <= sweater.Rect.Bottom)));
    }

    [Fact]
    public void A_folded_shirt_worn_on_its_own_is_torso_wide_and_not_stretched()
    {
        var layout = OutfitMockup.Layout([Piece("top", "shirt", 900, 820, folded: true), Piece("bottom", "trousers", 300, 900)]);

        var shirt = Only(layout, 0);

        Assert.Null(shirt.Keep);
        Assert.InRange(shirt.Rect.Width, 40, 54);
        Assert.Equal(900 / (820 * (1 - OutfitMockup.FoldedCrop)), shirt.Rect.Width / shirt.Rect.Height, 0.01);
    }

    [Theory]
    [InlineData("Grey wool topcoat", "coat")]
    [InlineData("Camel overcoat", "coat")]
    [InlineData("Navy blazer", "blazer")]
    [InlineData("Denim trucker jacket", null)]
    [InlineData("Coated canvas jacket", null)]
    public void A_jacket_named_as_a_coat_hangs_like_one(string name, string? kind) =>
        Assert.Equal(kind, OutfitMockup.KindFromName(name));

    [Fact]
    public void Tells_a_folded_packshot_from_a_top_laid_flat_with_its_sleeves_out()
    {
        using var folded = MockupImage.Prepare(Shirt(sleeves: false), garment: true);
        using var flat = MockupImage.Prepare(Shirt(sleeves: true), garment: true);

        Assert.True(folded.Shape.Folded);
        Assert.False(flat.Shape.Folded);
    }

    [Fact]
    public void Cleans_a_pale_backdrop_halo_off_a_cream_garment_without_eating_into_it()
    {
        const int width = 300, height = 600, halo = 12;
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var fringe = new SKPaint { Color = new SKColor(236, 236, 236, 140) };
            canvas.DrawRect(40 - halo, 20, 220 + 2 * halo, 560, fringe);
            using var cream = new SKPaint { Color = new SKColor(234, 228, 212) };
            canvas.DrawRect(40, 20, 220, 560, cream);
        }

        using var image = MockupImage.Prepare(bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray(), garment: true);

        Assert.InRange(image.Shape.Width, 219, 221);
        Assert.InRange(image.Shape.Height, 559, 561);
        Assert.InRange((int)image.Cutout!.GetPixel(2, 280).Red, 232, 236);
    }

    [Fact]
    public void Renders_nothing_when_no_piece_has_a_cutout() =>
        Assert.Null(OutfitMockup.Render([new MockupSource("accessory", "gloves", null, Photo(300, 300))]));

    [Fact]
    public void Renders_cutouts_and_photos_to_a_webp_on_the_plate()
    {
        var bytes = OutfitMockup.Render([
            new MockupSource("top", "t-shirt", null, Cutout(400, 450, SKColors.Navy)),
            new MockupSource("bottom", "trousers", null, Cutout(240, 700, SKColors.Khaki)),
            new MockupSource("bag", "bag", null, Photo(300, 300)),
        ]);

        Assert.NotNull(bytes);
        using var image = SKBitmap.Decode(bytes);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(bytes, 0, 4));
        Assert.Equal((OutfitMockup.CanvasWidth, OutfitMockup.CanvasHeight), (image.Width, image.Height));
        var corner = image.GetPixel(4, 4);
        Assert.True(Math.Abs(corner.Red - 0xF2) <= 2 && Math.Abs(corner.Green - 0xEE) <= 2 && Math.Abs(corner.Blue - 0xE6) <= 2, corner.ToString());
    }

    private static byte[] Cutout(int width, int height, SKColor color)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = color };
            canvas.DrawRect(width * 0.1f, height * 0.05f, width * 0.8f, height * 0.9f, paint);
        }
        return bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    // A shirt shot from the front: folded into a solid block, or laid flat with its sleeves reaching out and down.
    private static byte[] Shirt(bool sleeves)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(700, 800, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = new SKColor(160, 196, 236), IsAntialias = true };
            if (!sleeves) canvas.DrawRect(150, 40, 400, 720, paint);
            else
            {
                canvas.DrawRect(200, 40, 300, 720, paint);
                using var builder = new SKPathBuilder();
                builder.MoveTo(200, 40); builder.LineTo(40, 380); builder.LineTo(110, 400); builder.LineTo(200, 200); builder.Close();
                builder.MoveTo(500, 40); builder.LineTo(660, 380); builder.LineTo(590, 400); builder.LineTo(500, 200); builder.Close();
                using var path = builder.Detach();
                canvas.DrawPath(path, paint);
            }
        }
        return bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    // A busy photo with no plain background, so it can't be cut out.
    private static byte[] Photo(int width, int height)
    {
        using var bitmap = new SKBitmap(width, height);
        var random = new Random(4);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
                bitmap.SetPixel(x, y, new SKColor((byte)random.Next(256), (byte)random.Next(256), (byte)random.Next(256)));
        return bitmap.Encode(SKEncodedImageFormat.Jpeg, 90).ToArray();
    }
}
