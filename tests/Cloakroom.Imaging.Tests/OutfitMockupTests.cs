using Cloakroom.Api;
using SkiaSharp;

namespace Cloakroom.ImagingTests;

public class OutfitMockupTests
{
    private static MockupSpec Piece(string slot, string category, float width, float height, string? kind = null, bool cutout = true) =>
        new(slot, category, kind, MockupShape.Box(width, height, cutout));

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
    public void A_piece_without_a_cutout_is_a_framed_tile_beside_the_figure()
    {
        var layout = OutfitMockup.Layout([
            Piece("top", "t-shirt", 500, 560),
            Piece("bottom", "trousers", 300, 900, cutout: false),
            Piece("shoes", "sneakers", 600, 280),
            Piece("accessory", "sunglasses", 400, 150, cutout: false),
        ]);

        var trousers = Only(layout, 1);
        var glasses = Only(layout, 3);

        Assert.Equal(MockupRole.Tile, trousers.Role);
        Assert.Equal(MockupRole.Tile, glasses.Role);
        Assert.Equal(trousers.Rect.Width, trousers.Rect.Height, 0.01);
        Assert.True(trousers.Rect.Right < layout.Figure.Left && glasses.Rect.Right < layout.Figure.Left);
        Assert.False(layout.Figure.IntersectsWith(trousers.Rect));
    }

    [Fact]
    public void Renders_cutouts_and_photos_to_a_webp_on_the_plate()
    {
        var bytes = OutfitMockup.Render([
            new MockupSource("top", "t-shirt", null, Cutout(400, 450, SKColors.Navy)),
            new MockupSource("bottom", "trousers", null, Cutout(240, 700, SKColors.Khaki)),
            new MockupSource("bag", "bag", null, Photo(300, 300)),
        ]);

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
