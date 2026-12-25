using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using System.Text.Json.Nodes;
using SkiaSharp;

namespace Cloakroom.Tests;

public class MockupTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static readonly Guid Mum = Guid.NewGuid();
    private static readonly Guid Stranger = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed record Seed(Garment Shirt, Garment Trousers, Garment Shoes, Garment MumsDress, Outfit Shared);

    private static async Task<Seed> SeedAsync(TestDb store, PhotoBlobs blobs)
    {
        using var db = store.Open(Guid.Empty);
        Garment Piece(string name, string category, Guid owner)
        {
            var g = Wardrobe.Piece(name, category, owner: owner);
            var asset = new MediaAsset { OwnerId = owner, GarmentId = g.Id, Kind = "display", BlobName = $"{g.Id}.png", ContentType = "image/png" };
            blobs.Photos[asset.BlobName] = Cutout();
            asset.Size = blobs.Photos[asset.BlobName].Length;
            g.DisplayAssetId = asset.Id;
            db.Media.Add(asset);
            db.Garments.Add(g);
            return g;
        }
        var shirt = Piece("Oxford shirt", "shirt", Adam);
        var trousers = Piece("Grey trousers", "trousers", Adam);
        var shoes = Piece("Brown loafers", "loafers", Adam);
        var dress = Piece("Blue dress", "dress", Mum);
        var outfit = new Outfit { OwnerId = Adam, Name = "Dinner", Items = [new() { GarmentId = shirt.Id, Slot = "top" }, new() { GarmentId = trousers.Id, Slot = "bottom", Order = 1 }] };
        db.Outfits.Add(outfit);
        db.Shares.Add(new Share { OwnerId = Adam, GranteeId = Mum, ResourceType = "outfit", ResourceId = outfit.Id });
        await db.SaveChangesAsync(Ct);
        return new(shirt, trousers, shoes, dress, outfit);
    }

    private static MockupService Service(CloakroomDb db, Guid me, PhotoBlobs blobs) =>
        new(db, new MediaStore(blobs), new ShareService(db, new CurrentAccount { Id = me }, Links.None), new MockupCache());

    [Fact]
    public void Items_are_one_to_ten_ids()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();

        Assert.Equal([a, b], MockupService.ParseItems($"{a:N}, {b}"));
        Assert.Null(MockupService.ParseItems(""));
        Assert.Null(MockupService.ParseItems($"{a},not-an-id"));
        Assert.Null(MockupService.ParseItems(string.Join(",", Enumerable.Range(0, 11).Select(_ => Guid.NewGuid()))));
    }

    [Fact]
    public async Task The_owner_gets_a_mockup_of_their_pieces_and_the_same_look_keeps_its_key()
    {
        using var store = new TestDb();
        var blobs = new PhotoBlobs();
        var seed = await SeedAsync(store, blobs);
        using var db = store.Open(Adam);
        var mockups = Service(db, Adam, blobs);

        var first = await mockups.RenderAsync([seed.Shirt.Id, seed.Trousers.Id, seed.Shoes.Id], Ct);
        var again = await mockups.RenderAsync([seed.Shirt.Id, seed.Trousers.Id, seed.Shoes.Id], Ct);

        Assert.NotNull(first);
        Assert.False(first.Shared);
        Assert.Equal("RIFF", System.Text.Encoding.ASCII.GetString(first.Image, 0, 4));
        Assert.Equal(first.ETag, again!.ETag);
    }

    [Fact]
    public async Task Someone_a_look_is_shared_with_gets_only_that_looks_pieces()
    {
        using var store = new TestDb();
        var blobs = new PhotoBlobs();
        var seed = await SeedAsync(store, blobs);
        using var db = store.Open(Mum);
        var mockups = Service(db, Mum, blobs);

        var shared = await mockups.RenderAsync([seed.Shirt.Id, seed.Trousers.Id], Ct);

        Assert.True(shared!.Shared);
        Assert.Null(await mockups.RenderAsync([seed.Shirt.Id, seed.Shoes.Id], Ct));
        // Their own piece and someone else's can't be mixed in one mockup.
        Assert.Null(await mockups.RenderAsync([seed.MumsDress.Id, seed.Shirt.Id], Ct));
    }

    [Fact]
    public async Task Strangers_and_revoked_shares_get_nothing()
    {
        using var store = new TestDb();
        var blobs = new PhotoBlobs();
        var seed = await SeedAsync(store, blobs);
        using (var db = store.Open(Stranger))
            Assert.Null(await Service(db, Stranger, blobs).RenderAsync([seed.Shirt.Id, seed.Trousers.Id], Ct));

        using (var db = store.Open(Adam))
        {
            var share = db.Shares.Single();
            share.RevokedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync(Ct);
        }
        using (var db = store.Open(Mum))
            Assert.Null(await Service(db, Mum, blobs).RenderAsync([seed.Shirt.Id, seed.Trousers.Id], Ct));
    }

    [Fact]
    public async Task ChatGPT_look_cards_lead_with_the_mockup()
    {
        using var store = new TestDb();
        var blobs = new PhotoBlobs();
        var seed = await SeedAsync(store, blobs);
        using var db = store.Open(Adam);
        var tools = new WidgetTools(null!, null!, db, new MediaStore(blobs), Links.None, Service(db, Adam, blobs));

        var result = await tools.Cards("Dinner", outfit_ids: [seed.Shared.Id], looks: [new LookInput("Easy", [seed.Shirt.Id, seed.Shoes.Id]), new LookInput("Just the shirt", [seed.Shirt.Id])]);

        var looks = JsonNode.Parse(result.StructuredContent!.Value.GetRawText())!["looks"]!.AsArray();
        var images = result.Meta!["cloakroom/images"]!.AsObject();
        Assert.All(looks.Take(2), l => Assert.StartsWith("data:image/webp;base64,", (string?)images[(string)l!["mockup"]!]));
        Assert.NotEqual((string?)looks[0]!["mockup"], (string?)looks[1]!["mockup"]);
        Assert.Null(looks[2]!["mockup"]);
    }

    private static byte[] Cutout()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(200, 240, SKColorType.Rgba8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { Color = SKColors.SteelBlue };
            canvas.DrawRect(20, 10, 160, 220, paint);
        }
        return bitmap.Encode(SKEncodedImageFormat.Png, 100).ToArray();
    }

    private sealed class PhotoBlobs : BlobServiceClient
    {
        public readonly Dictionary<string, byte[]> Photos = [];
        public override BlobContainerClient GetBlobContainerClient(string blobContainerName) => new Container(this);

        private sealed class Container(PhotoBlobs owner) : BlobContainerClient
        {
            public override BlobClient GetBlobClient(string blobName) => new Blob(owner, blobName);
        }

        private sealed class Blob(PhotoBlobs owner, string name) : BlobClient
        {
            public override Task<Stream> OpenReadAsync(long position = 0, int? bufferSize = null, BlobRequestConditions? conditions = null, CancellationToken cancellationToken = default) =>
                Task.FromResult<Stream>(new MemoryStream(owner.Photos[name]));

            public override Task<Stream> OpenReadAsync(BlobOpenReadOptions options, CancellationToken cancellationToken = default) =>
                Task.FromResult<Stream>(new MemoryStream(owner.Photos[name]));
        }
    }
}
