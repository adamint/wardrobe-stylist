using System.Net;
using System.Net.Http.Headers;
using Azure.Storage.Blobs;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Cloakroom.Tests;

public class McpPhotoFetcherTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0x0D, 0x49, 0x48, 0x44, 0x52, .. new byte[64]];

    private static McpPhotoFetcher Fetcher(FakeHandler handler, long max = 1024, string publicAddress = "93.184.216.34") =>
        new(new FakeHttpFactory(handler), Options.Create(new CloakroomOptions { MaxUploadBytes = max }))
        {
            Resolve = (host, _) => Task.FromResult(host switch
            {
                "sneaky.example" => new[] { IPAddress.Parse("10.0.0.5") },
                "mixed.example" => [IPAddress.Parse("93.184.216.34"), IPAddress.Parse("192.168.1.1")],
                _ => [IPAddress.Parse(publicAddress)],
            }),
        };

    private static HttpResponseMessage Bytes(byte[] body, string? type = "image/png")
    {
        var content = new ByteArrayContent(body);
        if (type is not null) content.Headers.ContentType = new MediaTypeHeaderValue(type);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
    }

    [Theory]
    [InlineData("http://files.example/photo.png")]
    [InlineData("https://localhost/photo.png")]
    [InlineData("https://printer.local/photo.png")]
    [InlineData("https://127.0.0.1/photo.png")]
    [InlineData("https://10.1.2.3/photo.png")]
    [InlineData("https://169.254.169.254/latest/meta-data")]
    [InlineData("https://[::1]/photo.png")]
    [InlineData("https://[fd00::1]/photo.png")]
    [InlineData("https://sneaky.example/photo.png")]
    [InlineData("https://mixed.example/photo.png")]
    [InlineData("https://files.example:8443/photo.png")]
    [InlineData("https://user:pass@files.example/photo.png")]
    [InlineData("file:///etc/passwd")]
    public async Task Private_or_non_https_links_are_refused_before_any_request(string url)
    {
        var handler = new FakeHandler(_ => Bytes(Png));

        await Assert.ThrowsAsync<ServiceException>(() => Fetcher(handler).FetchAsync(url, ct: Ct));

        Assert.Empty(handler.Seen);
    }

    [Fact]
    public async Task A_redirect_to_a_private_address_is_refused()
    {
        var handler = new FakeHandler(r => r.RequestUri!.Host == "files.example"
            ? new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://169.254.169.254/latest/meta-data") } }
            : Bytes(Png));

        var error = await Assert.ThrowsAsync<ServiceException>(() => Fetcher(handler).FetchAsync("https://files.example/photo.png", ct: Ct));

        Assert.Contains("private address", error.Message);
        Assert.Single(handler.Seen);
    }

    [Fact]
    public async Task A_declared_length_over_the_upload_limit_is_refused()
    {
        var handler = new FakeHandler(_ =>
        {
            var response = Bytes(Png);
            response.Content.Headers.ContentLength = 4096;
            return response;
        });

        var error = await Assert.ThrowsAsync<ServiceException>(() => Fetcher(handler, max: 1024).FetchAsync("https://files.example/photo.png", ct: Ct));

        Assert.Equal(413, error.Status);
    }

    [Fact]
    public async Task A_body_over_the_upload_limit_is_refused_without_a_length()
    {
        var handler = new FakeHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new MemoryStream([.. Png, .. new byte[4096]])) { Headers = { ContentType = new MediaTypeHeaderValue("image/png") } },
        });

        var error = await Assert.ThrowsAsync<ServiceException>(() => Fetcher(handler, max: 1024).FetchAsync("https://files.example/photo.png", ct: Ct));

        Assert.Equal(413, error.Status);
    }

    [Theory]
    [InlineData("text/html", "image/png")]
    [InlineData("image/png", "application/pdf")]
    public async Task A_type_that_isnt_a_photo_is_refused(string served, string declared)
    {
        var handler = new FakeHandler(_ => Bytes(Png, served));

        var error = await Assert.ThrowsAsync<ServiceException>(() => Fetcher(handler).FetchAsync("https://files.example/photo.png", declared, Ct));

        Assert.Equal(415, error.Status);
    }

    [Fact]
    public async Task Bytes_that_arent_an_image_are_refused_even_with_an_image_type()
    {
        var handler = new FakeHandler(_ => Bytes("<html>not a photo</html>"u8.ToArray()));

        var error = await Assert.ThrowsAsync<ServiceException>(() => Fetcher(handler).FetchAsync("https://files.example/photo.png", ct: Ct));

        Assert.Equal(415, error.Status);
    }

    [Fact]
    public async Task A_public_photo_downloads()
    {
        var handler = new FakeHandler(_ => Bytes(Png, "application/octet-stream"));

        await using var body = await Fetcher(handler).FetchAsync("https://files.example/photo.png", "image/png", Ct);

        Assert.Equal(Png.Length, body.Length);
        Assert.Equal(0, body.Position);
    }
}

public class PhotoRevisionDecisionTests
{
    private static readonly Guid Adam = Guid.NewGuid();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static GarmentService Service(CloakroomDb db) =>
        new(db, new CurrentAccount { Id = Adam }, new MediaStore(new BlobServiceClient("UseDevelopmentStorage=true")),
            new JobQueue(new FakeQueues()), Links.None, new FakeHttpFactory(new FakeHandler(_ => null)), Options.Create(new CloakroomOptions()),
            Options.Create(new WebIqOptions()), NullLogger<GarmentService>.Instance);

    private static async Task<(Garment Garment, PhotoRevision First, PhotoRevision Second)> SeedAsync(TestDb store, RevisionStatus second)
    {
        await using var db = store.Open(Adam);
        var g = Wardrobe.Piece("Linen shirt", "shirt", owner: Adam);
        var first = new PhotoRevision { OwnerId = Adam, GarmentId = g.Id, Number = 1, Status = RevisionStatus.Ready };
        var next = new PhotoRevision { OwnerId = Adam, GarmentId = g.Id, Number = 2, Status = second };
        db.Garments.Add(g);
        db.Revisions.AddRange(first, next);
        await db.SaveChangesAsync(Ct);
        return (g, first, next);
    }

    [Fact]
    public async Task An_older_revision_cant_be_approved_once_a_newer_one_is_ready()
    {
        using var store = new TestDb();
        var (g, first, second) = await SeedAsync(store, RevisionStatus.Ready);
        await using var db = store.Open(Adam);
        var version = (await db.Garments.FindAsync([g.Id], Ct))!.Version;

        var error = await Assert.ThrowsAsync<ServiceException>(() => Service(db).DecideRevisionAsync(g.Id, first.Id, "approve", version, 1));

        Assert.Equal(409, error.Status);
        Assert.Contains($"revision 2", error.Message);
        Assert.Contains(second.Id.ToString(), error.Message);
    }

    [Fact]
    public async Task A_stale_garment_version_is_refused_with_the_current_one()
    {
        using var store = new TestDb();
        var (g, _, second) = await SeedAsync(store, RevisionStatus.Ready);
        await using var db = store.Open(Adam);
        var version = (await db.Garments.FindAsync([g.Id], Ct))!.Version;

        var error = await Assert.ThrowsAsync<ServiceException>(() => Service(db).DecideRevisionAsync(g.Id, second.Id, "approve", version - 1, 2));

        Assert.Equal(409, error.Status);
        Assert.Contains($"version {version}", error.Message);
        await using var check = store.Open(Adam);
        Assert.Equal(RevisionStatus.Ready, (await check.Revisions.FindAsync([second.Id], Ct))!.Status);
    }

    [Fact]
    public async Task A_revision_number_that_doesnt_match_is_refused()
    {
        using var store = new TestDb();
        var (g, _, second) = await SeedAsync(store, RevisionStatus.Ready);
        await using var db = store.Open(Adam);

        var error = await Assert.ThrowsAsync<ServiceException>(() => Service(db).DecideRevisionAsync(g.Id, second.Id, "approve", null, 1));

        Assert.Equal(409, error.Status);
    }

    [Fact]
    public async Task The_revision_shown_is_approved_and_a_retry_is_a_no_op()
    {
        using var store = new TestDb();
        var (g, first, _) = await SeedAsync(store, RevisionStatus.Pending);
        await using var db = store.Open(Adam);
        var version = (await db.Garments.FindAsync([g.Id], Ct))!.Version;
        var garments = Service(db);

        await garments.DecideRevisionAsync(g.Id, first.Id, "approve", version, 1);
        var retry = await garments.DecideRevisionAsync(g.Id, first.Id, "approve", version, 1);

        Assert.Contains("unchanged = True", retry.ToString());
        await using var check = store.Open(Adam);
        Assert.Equal(first.Id, (await check.Garments.FindAsync([g.Id], Ct))!.ApprovedRevisionId);
    }
}
