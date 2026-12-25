using SkiaSharp;

namespace Cloakroom.ImagingTests;

public class ImagingTests
{
    private static readonly Rgba Red = new(200, 30, 40);
    private static readonly Rgba Blue = new(30, 60, 200);
    private static readonly Rgba Plate = new(0xF5, 0xF3, 0xEF);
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
    public void GarmentSheetLaysPiecesOutInReadingOrderOnWhite()
    {
        var white = new Rgba(255, 255, 255);
        var pieces = Enumerable.Range(0, 4).Select(_ => Generate(100, 200, SKEncodedImageFormat.Png, Red)).ToList();
        using (var cutout = new SKBitmap(100, 100, SKColorType.Rgba8888, SKAlphaType.Premul))
        {
            using (var canvas = new SKCanvas(cutout))
            {
                canvas.Clear(SKColors.Transparent);
                using var paint = new SKPaint { Color = new SKColor(Blue.R, Blue.G, Blue.B) };
                canvas.DrawRect(SKRectI.Create(25, 25, 50, 50), paint);
            }
            using var data = cutout.Encode(SKEncodedImageFormat.Png, 100);
            pieces.Add(data.ToArray());
        }

        using var sheet = Imaging.GarmentSheet(pieces);

        Assert.Equal((1024, 1536), (sheet.Width, sheet.Height));
        Assert.Equal((3, 2), Imaging.SheetGrid(5));
        AssertNear(Red, sheet.GetPixel(170, 384));
        AssertNear(white, sheet.GetPixel(3, 3));
        // The fifth piece is in the second row's middle cell, scaled up to fill it, its transparent edge flattened to white.
        AssertNear(Blue, sheet.GetPixel(511, 1152));
        AssertNear(white, sheet.GetPixel(370, 1152));
        AssertNear(white, sheet.GetPixel(850, 1152));
        Assert.Equal((1, 1), Imaging.SheetGrid(1));
        Assert.Equal((2, 2), Imaging.SheetGrid(4));
        Assert.Equal((3, 4), Imaging.SheetGrid(12));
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
    public void CatalogCutsOutTheGarmentOntoATransparentCanvas()
    {
        var navy = new Rgba(32, 44, 78);
        using var photo = Imaging.Load(Generate(400, 500, SKEncodedImageFormat.Png, new Rgba(240, 240, 238), marker: navy, markerRect: SKRectI.Create(100, 100, 200, 300)));

        var analysis = Imaging.Analyze(photo);
        var (edited, notes) = Imaging.Catalog(photo, new EditOptions());
        using var _ = edited;

        Assert.Equal("navy", analysis.ColorName);
        Assert.Equal("solid", analysis.Pattern);
        Assert.Equal((1600, 2000), (edited.Width, edited.Height));
        Assert.Equal(0, edited.GetPixel(10, 10).A);
        Assert.Equal(255, edited.GetPixel(800, 1000).A);
        AssertNear(navy, edited.GetPixel(800, 1000), 10);
        Assert.Contains("Background removed", notes);
        var quality = Imaging.Inspect(edited).Alpha!;
        Assert.True(quality.Fragments < 0.006 && quality.Holes < 0.004 && quality.Halo < 35, quality.ToString());
    }

    [Fact]
    public void AnEvenPhotoDoesNotSeparateSoItIsNoCatalogPhoto()
    {
        using var flat = Imaging.Load(Generate(300, 400, SKEncodedImageFormat.Png, Red));
        using var item = Imaging.Load(Generate(300, 400, SKEncodedImageFormat.Png, Plate, marker: Blue, markerRect: SKRectI.Create(80, 100, 140, 200)));

        Assert.False(Imaging.Separates(flat));
        Assert.True(Imaging.Separates(item));
    }

    [Fact]
    public void InspectMeasuresTheBackdropAndFindsAClippedItem()
    {
        using var centered = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Plate, marker: Blue, markerRect: SKRectI.Create(100, 100, 200, 200)));
        using var clipped = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Plate, marker: Blue, markerRect: SKRectI.Create(0, 100, 200, 200)));
        using var red = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Red, marker: Blue, markerRect: SKRectI.Create(100, 100, 200, 200)));

        var ok = Imaging.Inspect(centered);
        Assert.True(ok.Found);
        Assert.False(ok.TouchesEdge);
        Assert.True(ok.PlateDistance < 5);
        Assert.InRange(ok.Coverage, 0.2, 0.3);
        Assert.True(Imaging.Inspect(clipped).TouchesEdge);
        Assert.True(Imaging.Inspect(red).PlateDistance > 45);
    }

    [Fact]
    public void StageCentersTheItemOnThePlateAndMatchesTheBackdrop()
    {
        // A slightly cooler backdrop than the plate, with the item off center.
        using var generated = Imaging.Load(Generate(1024, 1536, SKEncodedImageFormat.Png, new Rgba(232, 228, 222), marker: Blue, markerRect: SKRectI.Create(100, 200, 400, 600)));

        var (staged, notes) = Imaging.Stage(generated, new EditOptions(), accessory: false);
        using var _ = staged;

        Assert.Equal((1600, 2000), (staged.Width, staged.Height));
        Assert.Equal(0, staged.GetPixel(5, 5).A);
        AssertNear(Blue, staged.GetPixel(800, 1000));
        var inspection = Imaging.Inspect(staged);
        Assert.False(inspection.TouchesEdge);
        Assert.NotNull(inspection.Alpha);
        Assert.Contains("even margins", notes);
    }

    [Fact]
    public void StageFindsAPaleItemOnAPaleBackdrop()
    {
        // An off-white tee on the cream backdrop, small and off center.
        var pale = new Rgba(250, 248, 242);
        using var generated = Imaging.Load(Generate(1024, 1536, SKEncodedImageFormat.Png, Plate, marker: pale, markerRect: SKRectI.Create(100, 200, 300, 400)));

        var (staged, _) = Imaging.Stage(generated, new EditOptions(), accessory: false);
        using var _ = staged;

        // Scaled up to the catalog margins rather than left small in the whole frame.
        AssertNear(pale, staged.GetPixel(800, 1000));
        AssertNear(pale, staged.GetPixel(800, 400));
        Assert.Equal(0, staged.GetPixel(800, 80).A);
    }

    [Fact]
    public void ColorMatchPullsADriftedGarmentBackWithoutTouchingTheBackdrop()
    {
        // The model turned a muted taupe into chocolate brown.
        var taupe = new Rgba(125, 110, 98);
        using var reference = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Plate, marker: taupe, markerRect: SKRectI.Create(100, 100, 200, 200)));
        using var generated = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Plate, marker: new Rgba(110, 70, 45), markerRect: SKRectI.Create(100, 100, 200, 200)));
        var target = ColorFidelity.Measure(reference, clean: true, whiteBalance: false)!;

        var (before, after, _) = ColorFidelity.Match(generated, target, lightness: 1)!.Value;

        Assert.True(before > 20 && after < 6, $"{before:0.0} -> {after:0.0}");
        AssertNear(taupe, generated.GetPixel(200, 200), 12);
        Assert.Equal(Plate, generated.GetPixel(5, 5));
    }

    [Fact]
    public void ColorMatchIsGentleWhenTheReferenceColorIsUnclear()
    {
        var target = new GarmentColor(47, 3, 7, 0, 0, 0, Confident: false, "gray-world");
        using var generated = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Plate, marker: new Rgba(110, 70, 45), markerRect: SKRectI.Create(100, 100, 200, 200)));

        var (before, after, _) = ColorFidelity.Match(generated, target, lightness: 1)!.Value;

        // Half the way, no further: an unclear reference mustn't repaint the garment.
        Assert.InRange(after, before * 0.35, before * 0.75);
    }

    [Fact]
    public void ColorMatchDoesNotBrightenCordsOrEdgesIntoAHalo()
    {
        // Flat black shorts with a light cord; the packshot's fabric has more texture, so the spread is stretched.
        var cord = new Rgba(200, 200, 200);
        using var generated = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Plate, marker: new Rgba(30, 30, 30), markerRect: SKRectI.Create(100, 100, 200, 200)));
        using (var strip = new Photo(10, 120, cord)) generated.Draw(strip, 195, 120);
        var target = new GarmentColor(12, 0, 0, 8, 1, 1, Confident: true, "none");

        ColorFidelity.Match(generated, target, lightness: 1);

        AssertNear(cord, generated.GetPixel(200, 180), 12);
    }

    [Fact]
    public void FloorBetweenTheLegsIsNotTakenForTheGarment()
    {
        // Light gray joggers on a wood floor, legs apart, so the middle of the photo is more floor than fabric.
        var gray = new Rgba(178, 178, 176);
        using var photo = Imaging.Load(Generate(600, 600, SKEncodedImageFormat.Png, new Rgba(196, 160, 122)));
        using (var leg = new Photo(110, 500, gray)) { photo.Draw(leg, 120, 50); photo.Draw(leg, 370, 50); }
        var target = ColorFidelity.Measure(photo, clean: false, whiteBalance: true)!;
        // The model got them about right, a little cool.
        using var generated = Imaging.Load(Generate(600, 600, SKEncodedImageFormat.Png, Plate, marker: new Rgba(168, 172, 182), markerRect: SKRectI.Create(150, 100, 300, 400)));

        ColorFidelity.Match(generated, target, lightness: 0.5);

        var fixedGray = generated.GetPixel(300, 300);
        Assert.True(fixedGray.R - fixedGray.B < 8, $"pulled toward the floor: {fixedGray}");
        AssertNear(gray, fixedGray, 12);
    }

    [Fact]
    public void WhiteBalanceTakesTheWarmCastOutOfAPhonePhoto()
    {
        // A gray garment on a wood floor with the warm cast a phone leaves behind, and a white logo print.
        using var photo = Imaging.Load(Generate(600, 600, SKEncodedImageFormat.Png, new Rgba(190, 150, 105)));
        using (var garment = new Photo(400, 400, new Rgba(140, 134, 122))) photo.Draw(garment, 100, 100);
        using (var print = new Photo(40, 40, new Rgba(242, 236, 222))) photo.Draw(print, 380, 140);

        var raw = ColorFidelity.Measure(photo, clean: false, whiteBalance: false)!;
        var balanced = ColorFidelity.Measure(photo, clean: false, whiteBalance: true)!;

        Assert.Equal("neutral", balanced.Balance);
        Assert.True(raw.B > 4, $"raw b {raw.B:0.0}");
        Assert.True(Math.Abs(balanced.B) < raw.B / 2, $"balanced b {balanced.B:0.0}, raw {raw.B:0.0}");
        Assert.True(balanced.Confident);
    }

    [Fact]
    public void CreamDrawcordsAreNotMistakenForWhite()
    {
        // Heathered green with cream cords on wood: neither the cords nor the floor is a neutral, so the green stays green.
        using var photo = Imaging.Load(Generate(600, 600, SKEncodedImageFormat.Png, new Rgba(200, 165, 125)));
        using (var garment = new Photo(400, 400, new Rgba(52, 62, 58))) photo.Draw(garment, 100, 100);
        using (var cord = new Photo(12, 160, new Rgba(232, 220, 190))) photo.Draw(cord, 290, 200);

        var raw = ColorFidelity.Measure(photo, clean: false, whiteBalance: false)!;
        var balanced = ColorFidelity.Measure(photo, clean: false, whiteBalance: true)!;

        Assert.Equal("gray-world", balanced.Balance);
        Assert.False(balanced.Confident);
        Assert.True(Math.Abs(balanced.A - raw.A) < 1.5 && Math.Abs(balanced.B - raw.B) < 1.5, $"raw {raw.A:0.0},{raw.B:0.0} balanced {balanced.A:0.0},{balanced.B:0.0}");
    }

    [Fact]
    public void StageLeavesTheItemsColorAlone()
    {
        // A cooler backdrop gets matched to the plate; the item mustn't be tinted along with it.
        var taupe = new Rgba(125, 110, 98);
        using var generated = Imaging.Load(Generate(1024, 1536, SKEncodedImageFormat.Png, new Rgba(225, 228, 230), marker: taupe, markerRect: SKRectI.Create(300, 400, 400, 600)));

        var (staged, _) = Imaging.Stage(generated, new EditOptions(), accessory: false);
        using var _ = staged;

        AssertNear(taupe, staged.GetPixel(800, 1000), 3);
        Assert.Equal(0, staged.GetPixel(5, 5).A);
    }

    [Fact]
    public void CatalogRotatesAQuarterTurn()
    {
        using var photo = Imaging.Load(Generate(400, 200, SKEncodedImageFormat.Png, Plate, marker: Red, markerRect: SKRectI.Create(100, 50, 200, 100)));

        var (edited, notes) = Imaging.Catalog(photo, EditOptions.Parse("rotate right please", "flat"));
        using var _ = edited;

        Assert.Equal((1600, 2000), (edited.Width, edited.Height));
        Assert.Contains("Rotated right.", notes);
    }

    [Fact]
    public void CatalogNeverFramesAPhotoWithItsBackgroundKept()
    {
        // A garment on a busy floor that doesn't separate: no catalog photo, rather than the floor in a matte frame.
        using var photo = Imaging.Load(Generate(400, 500, SKEncodedImageFormat.Png, new Rgba(150, 120, 90)));

        var ex = Assert.Throws<UnsupportedPhotoException>(() => Imaging.Catalog(photo, new EditOptions()));
        Assert.Contains("Keep the original", ex.Message);
    }

    [Fact]
    public void MatteLeavesNoBackdropFringeAroundADarkGarment()
    {
        // Black shorts with a white drawcord, on the cream backdrop.
        using var generated = Imaging.Load(Generate(800, 1000, SKEncodedImageFormat.Png, Plate, marker: new Rgba(20, 20, 22), markerRect: SKRectI.Create(200, 250, 400, 500)));
        using (var cord = new Photo(8, 120, new Rgba(245, 245, 245))) generated.Draw(cord, 396, 300);

        using var cut = Imaging.Matte(generated);

        Assert.Equal(0, cut.GetPixel(20, 20).A);
        AssertNear(new Rgba(245, 245, 245), cut.GetPixel(400, 360), 6);
        var quality = Imaging.Quality(cut);
        Assert.True(quality.Halo < 35, $"halo {quality.Halo:0}");
        Assert.True(quality.Holes < 0.004 && quality.Fragments < 0.006, quality.ToString());
    }

    [Fact]
    public void AlphaQualityFindsFloorFragmentsHolesAndHalos()
    {
        using var clean = Cutout(new Rgba(40, 40, 40));
        using var fragment = Cutout(new Rgba(40, 40, 40));
        using (var rug = new Photo(30, 30, new Rgba(150, 120, 90))) fragment.Draw(rug, 20, 20);
        using var holey = Cutout(new Rgba(40, 40, 40));
        for (var i = 0; i < 20; i++) Clear(holey, 120 + i * 37 % 160, 140 + i * 53 % 240, 8, 8);
        using var halo = Cutout(new Rgba(40, 40, 40));
        using (var rim = new Photo(204, 304, new Rgba(240, 240, 240))) { using var inner = new Photo(200, 300, new Rgba(40, 40, 40)); rim.Draw(inner, 2, 2); halo.Draw(rim, 98, 98); }

        var ok = Imaging.Quality(clean);
        Assert.True(ok.Fragments == 0 && ok.Holes == 0 && ok.Halo < 10 && ok.Haze == 0, ok.ToString());
        Assert.True(Imaging.Quality(fragment).Fragments > 0.006);
        Assert.True(Imaging.Quality(holey).Holes > 0.004);
        Assert.True(Imaging.Quality(halo).Halo > 35);
    }

    [Fact]
    public void SmallSeeThroughPatchesInAModelCutoutAreFilledFromTheFabric()
    {
        var taupe = new Rgba(125, 110, 98);
        using var holey = Cutout(taupe);
        for (var i = 0; i < 20; i++) Clear(holey, 120 + i * 37 % 160, 140 + i * 53 % 240, 8, 8);

        using var cut = Imaging.Matte(holey);

        var quality = Imaging.Quality(cut);
        Assert.True(quality.Holes < 0.004, quality.ToString());
        AssertNear(taupe, cut.GetPixel(124, 144), 4);
        Assert.Equal(0, cut.GetPixel(5, 5).A);
    }

    [Fact]
    public void JpegAndThumbnailsOfACutoutAreFlattenedOntoWhiteNotBlack()
    {
        using var cut = Cutout(Blue);

        using var jpeg = Imaging.Decode(cut.Encode(PhotoFormat.Jpeg));
        AssertNear(new Rgba(255, 255, 255), jpeg.GetPixel(5, 5));
        var (thumb, type) = Imaging.ThumbnailWithType(cut);
        Assert.Equal("image/webp", type);
        using var decoded = Imaging.Decode(thumb);
        Assert.True(decoded.GetPixel(5, 5).A < 10);
        using var flat = Imaging.Decode(Imaging.FlatThumbnail(cut));
        AssertNear(new Rgba(255, 255, 255), flat.GetPixel(5, 5));
    }

    [Fact]
    public void ColorMatchOnACutoutLeavesTheTransparentBackgroundAlone()
    {
        var taupe = new Rgba(125, 110, 98);
        using var reference = Imaging.Load(Generate(400, 400, SKEncodedImageFormat.Png, Plate, marker: taupe, markerRect: SKRectI.Create(100, 100, 200, 200)));
        using var generated = Cutout(new Rgba(110, 70, 45));
        var target = ColorFidelity.Measure(reference, clean: true, whiteBalance: false)!;

        var (before, after, _) = ColorFidelity.Match(generated, target, lightness: 1)!.Value;

        Assert.True(before > 20 && after < 6, $"{before:0.0} -> {after:0.0}");
        Assert.Equal(0, generated.GetPixel(5, 5).A);
    }

    [Fact]
    public void TextureRestoreHeathersAFlatRenderOfAHeatheredKnit()
    {
        // The photo: heathered taupe, fine light and dark flecks. The render: the same taupe, flat.
        using var reference = Imaging.Load(Generate(600, 600, SKEncodedImageFormat.Png, Plate));
        using (var knit = Heathered(300, 300, new Rgba(140, 126, 112), 18)) reference.Draw(knit, 150, 150);
        using var generated = Cutout(new Rgba(140, 126, 112));

        var (refStd, genStd, applied) = TextureFidelity.Restore(generated, reference, referenceClean: true);

        Assert.True(applied, $"ref {refStd:0.0} gen {genStd:0.0}");
        var lumas = Enumerable.Range(0, 60).Select(i => (double)generated.GetPixel(150 + i * 2, 250).G).ToList();
        var mean = lumas.Average();
        Assert.True(Math.Sqrt(lumas.Average(v => (v - mean) * (v - mean))) > 2, "still flat");
        Assert.Equal(0, generated.GetPixel(5, 5).A);

        // A flat photo leaves a flat render alone.
        using var flatReference = Imaging.Load(Generate(600, 600, SKEncodedImageFormat.Png, Plate, marker: new Rgba(140, 126, 112), markerRect: SKRectI.Create(150, 150, 300, 300)));
        using var flat = Cutout(new Rgba(140, 126, 112));
        Assert.False(TextureFidelity.Restore(flat, flatReference, referenceClean: true).Applied);
    }

    private static Photo Cutout(Rgba color)
    {
        var photo = Photo.Empty(400, 500);
        using var item = new Photo(200, 300, color);
        photo.Draw(item, 100, 100);
        return photo;
    }

    private static Photo Heathered(int width, int height, Rgba color, int amount)
    {
        var photo = new Photo(width, height, color);
        var random = new Random(7);
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var d = random.Next(-amount, amount + 1);
                photo.Pixels[y * width + x] = new Rgba((byte)(color.R + d), (byte)(color.G + d), (byte)(color.B + d));
            }
        photo.Changed();
        return photo;
    }

    private static void Clear(Photo photo, int x0, int y0, int width, int height)
    {
        for (var y = y0; y < y0 + height; y++)
            for (var x = x0; x < x0 + width; x++)
                photo.Pixels[y * photo.Width + x] = default;
        photo.Changed();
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
