using SkiaSharp;

namespace Cloakroom.ImagingTests;

public class ImagingTests
{
    private static readonly Rgba Red = new(200, 30, 40);
    private static readonly Rgba Blue = new(30, 60, 200);
    private static readonly Rgba Plate = new(0xEE, 0xE7, 0xDA);
    private static readonly Rgba Paper = new(0xFA, 0xF9, 0xF4);

    [Theory]
    [InlineData(SKEncodedImageFormat.Jpeg)]
    [InlineData(SKEncodedImageFormat.Png)]
    [InlineData(SKEncodedImageFormat.Webp)]
    public void DecodesGeneratedPhotos(SKEncodedImageFormat format)
    {
        var bytes = Generate(64, 48, format, Red);

        using var photo = Imaging.Decode(bytes);

        Assert.Equal((64, 48), (photo.Width, photo.Height));
        AssertNear(Red, photo.GetPixel(32, 24));
    }

    [Fact]
    public void DecodesTheFirstFrameOfAGif()
    {
        byte[] gif = [0x47, 0x49, 0x46, 0x38, 0x39, 0x61, 0x01, 0x00, 0x01, 0x00, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0xFF, 0xFF, 0xFF,
            0x2C, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00, 0x02, 0x02, 0x44, 0x01, 0x00, 0x3B];

        using var photo = Imaging.Load(gif);

        Assert.Equal((1, 1), (photo.Width, photo.Height));
    }

    public static TheoryData<string, byte[]> Rejected => new()
    {
        // A valid BMP the codec itself could read: the header check has to stop it first.
        { "bmp", Bmp() },
        { "tiff", [0x49, 0x49, 0x2A, 0x00, 0x08, 0x00, 0x00, 0x00, .. new byte[64]] },
        { "garbage", [.. Enumerable.Range(0, 256).Select(i => (byte)(i * 37 + 11))] },
        { "empty", [] },
        { "jpeg header then garbage", [0xFF, 0xD8, 0xFF, .. Enumerable.Repeat((byte)0x42, 200)] },
    };

    [Theory]
    [MemberData(nameof(Rejected))]
    public void RejectsAnythingButTheAcceptedFormats(string name, byte[] bytes)
    {
        Assert.Throws<UnsupportedPhotoException>(() => Imaging.Decode(bytes));
        Assert.Throws<UnsupportedPhotoException>(() => Imaging.Load(bytes));
        Assert.NotNull(name);
    }

    [Fact]
    public void TheBmpFixtureIsOtherwiseDecodable()
    {
        using var codec = SKCodec.Create(SKData.CreateCopy(Bmp()));
        Assert.Equal(SKEncodedImageFormat.Bmp, codec.EncodedFormat);
    }

    // A red marker in the stored top-left corner of a 40 × 20 blue JPEG, and where the EXIF tag says it should appear.
    [Theory]
    [InlineData(1, false, false, false)]
    [InlineData(2, false, true, false)]
    [InlineData(3, false, true, true)]
    [InlineData(4, false, false, true)]
    [InlineData(5, true, false, false)]
    [InlineData(6, true, true, false)]
    [InlineData(7, true, true, true)]
    [InlineData(8, true, false, true)]
    public void AppliesTheExifOrientation(int orientation, bool turned, bool right, bool bottom)
    {
        var jpeg = WithOrientation(Generate(40, 20, SKEncodedImageFormat.Jpeg, Blue, marker: Red), (ushort)orientation);

        using var stored = Imaging.Decode(jpeg);
        using var shown = Imaging.Load(jpeg);

        Assert.Equal((40, 20), (stored.Width, stored.Height));
        Assert.Equal(turned ? (20, 40) : (40, 20), (shown.Width, shown.Height));
        var x = right ? shown.Width - 3 : 2;
        var y = bottom ? shown.Height - 3 : 2;
        AssertNear(Red, shown.GetPixel(x, y));
        AssertNear(Blue, shown.GetPixel(shown.Width - 1 - x, shown.Height - 1 - y));
    }

    [Fact]
    public void LoadCapsTheWorkingSize()
    {
        using var photo = Imaging.Load(Generate(3000, 1500, SKEncodedImageFormat.Png, Red));

        Assert.Equal((2400, 1200), (photo.Width, photo.Height));
        AssertNear(Red, photo.GetPixel(1200, 600));
    }

    [Fact]
    public void ThumbnailIsPaddedOntoThePlate()
    {
        using var wide = Imaging.Load(Generate(1000, 500, SKEncodedImageFormat.Png, Red));

        using var thumb = Imaging.Decode(Imaging.Thumbnail(wide));

        Assert.Equal((480, 600), (thumb.Width, thumb.Height));
        AssertNear(Plate, thumb.GetPixel(240, 10));
        AssertNear(Plate, thumb.GetPixel(240, 590));
        AssertNear(Red, thumb.GetPixel(240, 300));
    }

    [Fact]
    public void ThumbnailEnlargesSmallPhotos()
    {
        using var small = Imaging.Load(Generate(100, 100, SKEncodedImageFormat.Png, Red));

        using var thumb = Imaging.Decode(Imaging.Thumbnail(small));

        Assert.Equal((480, 600), (thumb.Width, thumb.Height));
        AssertNear(Red, thumb.GetPixel(5, 300));
        AssertNear(Plate, thumb.GetPixel(240, 40));
    }

    [Fact]
    public void LookBoardIsFixedSizeOnPaper()
    {
        var portrait = Generate(300, 600, SKEncodedImageFormat.Jpeg, Blue);
        var pieces = Enumerable.Range(0, 7).Select(_ => Generate(200, 200, SKEncodedImageFormat.Png, Red)).ToList();

        using var board = Imaging.LookBoard(portrait, pieces);

        Assert.Equal((1600, 1000), (board.Width, board.Height));
        AssertNear(Paper, board.GetPixel(5, 5));
        AssertNear(Blue, board.GetPixel(32 + 310, 500));
    }

    [Fact]
    public void ToPngIsAPngNoLargerThan1536()
    {
        var png = Imaging.ToPng(Generate(2000, 1000, SKEncodedImageFormat.Jpeg, Red));

        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]);
        using var photo = Imaging.Decode(png);
        Assert.Equal((1536, 768), (photo.Width, photo.Height));
    }

    [Fact]
    public void RejectsPhotosOverThePixelCap()
    {
        // A real 16 × 16 JPEG whose frame header claims 8000 × 8000: the cap must trip before anything is allocated.
        var bomb = WithFrameSize(Generate(16, 16, SKEncodedImageFormat.Jpeg, Red), 8000, 8000);

        var ex = Assert.Throws<UnsupportedPhotoException>(() => Imaging.Decode(bomb));
        Assert.Contains("too large", ex.Message);
        Assert.Throws<UnsupportedPhotoException>(() => Imaging.Load(bomb));
    }

    [Fact]
    public void CatalogueCutsOutTheGarmentOntoThePlate()
    {
        var navy = new Rgba(32, 44, 78);
        using var photo = Imaging.Load(Generate(400, 500, SKEncodedImageFormat.Png, new Rgba(240, 240, 238), marker: navy, markerRect: SKRectI.Create(100, 100, 200, 300)));

        var analysis = Imaging.Analyze(photo);
        var (edited, notes) = Imaging.Catalogue(photo, new EditOptions());
        using var _ = edited;

        Assert.Equal("navy", analysis.ColorName);
        Assert.Equal("solid", analysis.Pattern);
        Assert.Equal((1600, 2000), (edited.Width, edited.Height));
        AssertNear(Plate, edited.GetPixel(10, 10));
        Assert.Equal(255, edited.GetPixel(800, 1000).A);
        Assert.Contains("neutral background", notes);
    }

    [Fact]
    public void CatalogueRotatesAQuarterTurn()
    {
        using var photo = Imaging.Load(Generate(400, 200, SKEncodedImageFormat.Png, Red));

        var (edited, notes) = Imaging.Catalogue(photo, EditOptions.Parse("rotate right please", "flat"));
        using var _ = edited;

        Assert.Equal((1600, 2000), (edited.Width, edited.Height));
        Assert.Contains("Rotated right.", notes);
    }

    private static byte[] Generate(int width, int height, SKEncodedImageFormat format, Rgba fill, Rgba? marker = null, SKRectI? markerRect = null)
    {
        using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Premul);
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(new SKColor(fill.R, fill.G, fill.B));
            if (marker is { } m)
            {
                using var paint = new SKPaint { Color = new SKColor(m.R, m.G, m.B) };
                canvas.DrawRect(markerRect ?? SKRectI.Create(0, 0, 8, 8), paint);
            }
        }
        using var data = bitmap.Encode(format, 95);
        return data.ToArray();
    }

    // Inserts an APP1 Exif segment holding just the orientation tag, straight after the JPEG's SOI marker.
    private static byte[] WithOrientation(byte[] jpeg, ushort orientation)
    {
        byte[] tiff =
        [
            (byte)'M', (byte)'M', 0x00, 0x2A, 0x00, 0x00, 0x00, 0x08,
            0x00, 0x01,
            0x01, 0x12, 0x00, 0x03, 0x00, 0x00, 0x00, 0x01, (byte)(orientation >> 8), (byte)orientation, 0x00, 0x00,
            0x00, 0x00, 0x00, 0x00,
        ];
        byte[] payload = [.. "Exif\0\0"u8, .. tiff];
        var length = payload.Length + 2;
        return [jpeg[0], jpeg[1], 0xFF, 0xE1, (byte)(length >> 8), (byte)length, .. payload, .. jpeg[2..]];
    }

    private static byte[] WithFrameSize(byte[] jpeg, int width, int height)
    {
        var bytes = (byte[])jpeg.Clone();
        for (var i = 2; i + 9 < bytes.Length;)
        {
            if (bytes[i] != 0xFF) throw new InvalidOperationException("Lost track of the JPEG markers.");
            var type = bytes[i + 1];
            if (type is >= 0xC0 and <= 0xC2)
            {
                bytes[i + 5] = (byte)(height >> 8); bytes[i + 6] = (byte)height;
                bytes[i + 7] = (byte)(width >> 8); bytes[i + 8] = (byte)width;
                return bytes;
            }
            i += 2 + (bytes[i + 2] << 8 | bytes[i + 3]);
        }
        throw new InvalidOperationException("No frame header found.");
    }

    // 1 × 1, 24-bit, uncompressed.
    private static byte[] Bmp()
    {
        byte[] bmp = new byte[58];
        bmp[0] = (byte)'B'; bmp[1] = (byte)'M';
        BitConverter.TryWriteBytes(bmp.AsSpan(2), 58);
        BitConverter.TryWriteBytes(bmp.AsSpan(10), 54);
        BitConverter.TryWriteBytes(bmp.AsSpan(14), 40);
        BitConverter.TryWriteBytes(bmp.AsSpan(18), 1);
        BitConverter.TryWriteBytes(bmp.AsSpan(22), 1);
        BitConverter.TryWriteBytes(bmp.AsSpan(26), (short)1);
        BitConverter.TryWriteBytes(bmp.AsSpan(28), (short)24);
        BitConverter.TryWriteBytes(bmp.AsSpan(34), 4);
        bmp[54] = 0xFF;
        return bmp;
    }

    private static void AssertNear(Rgba expected, Rgba actual, int tolerance = 8)
    {
        Assert.True(
            Math.Abs(expected.R - actual.R) <= tolerance && Math.Abs(expected.G - actual.G) <= tolerance && Math.Abs(expected.B - actual.B) <= tolerance,
            $"Expected about {expected}, got {actual}.");
    }
}
